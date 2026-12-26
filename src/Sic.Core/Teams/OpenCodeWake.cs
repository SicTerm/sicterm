using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>What the session of an OpenCode lead's last prompt does, as the plugin's events have it.</summary>
public enum OpenCodeTurn
{
    Unknown,
    Working,
    /// <summary>Its last turn ended by itself.</summary>
    Idle,
    /// <summary>Its last turn failed.</summary>
    Error,
    /// <summary>Its last turn was stopped, by Esc or a declined permission: nothing goes on until the user writes again, or clicks Resume lead.</summary>
    Stopped,
    /// <summary>The user has undone its last messages. The next one drops them for good, and until then OpenCode would keep a wake without a turn.</summary>
    Undone
}

/// <summary>Whether the plugin can wake its session.</summary>
public enum OpenCodeSupport
{
    Ok,
    /// <summary>This OpenCode lacks a call a wake needs.</summary>
    Unsupported,
    /// <summary>OpenCode unloaded the session's folder after a rest, and the plugin with it. It loads both again once the user goes on there.</summary>
    Unloaded
}

/// <summary>What came of a wake given to the plugin.</summary>
public enum OpenCodeOutcome
{
    /// <summary>The plugin has it, and is still looking whether the session rests.</summary>
    Received,
    /// <summary>OpenCode has it, and no turn has taken it yet.</summary>
    Sent,
    /// <summary>A turn began with it.</summary>
    Taken,
    /// <summary>It was not given to OpenCode: the session no longer rested, or was no longer the one of the last prompt.</summary>
    Refused,
    /// <summary>It was not given to OpenCode, which did not answer for the session.</summary>
    Unanswered,
    /// <summary>OpenCode did not take it, or the user took it out of the queue.</summary>
    Failed
}

/// <summary>One report of the plugin's: always the whole state, so one lost or sent again changes nothing.</summary>
/// <param name="Link">The plugin's own word for itself, new with each OpenCode process.</param>
/// <param name="Process">The process the report came from, by Windows' word and not the plugin's (<see cref="PipeClient"/>).</param>
/// <param name="Session">The session of the user's last prompt in this process, before one the session it was started with; null for none, or none for sure.</param>
/// <param name="Error">The type of the error the last turn failed with.</param>
/// <param name="Asking">A permission prompt or a question of its session is open.</param>
/// <param name="User">When the user last stopped a turn of its session, and last wrote there, as far as the plugin heard or OpenCode keeps it.</param>
public sealed record OpenCodeReport(string Link, int Process, OpenCodeSupport Support, string? Session, OpenCodeTurn Turn, string? Error, bool Asking, (string Id, OpenCodeOutcome Outcome)? Wake, LeadUser User = default)
{
    /// <summary>No session is named only as a prompt is being looked up, which may have gone to another one: the user's, or one of a subagent of OpenCode's own.</summary>
    public bool Looking { get; init; }
}

/// <summary>The config layer a lead is started with.</summary>
/// <param name="Without">Why SicTerm's plugin is not in it; null when it is.</param>
public sealed record OpenCodeLayer(string Content, string? Without);

/// <summary>A wake as the plugin gets it: the session it is for, its id and whether the user clicked for it. The words are not sent: the plugin has those of <see cref="WakeMessage"/>.</summary>
public sealed record OpenCodeNotice(string Session, string Id, bool Pressed);

/// <summary>
/// How an OpenCode lead is woken: SicTerm's plugin, in <c>Assets\opencode</c> beside SicTerm.exe and named in the launch's own config layer
/// (<see cref="WithPlugin"/>), connects to the control pipe as the lead's pane, reports its session's state (<see cref="State"/>) and holds one
/// call open that is answered with a wake (<see cref="Wait"/>). It then adds one fixed notice to that session as OpenCode's own synthetic message
/// (recorded from OpenCode 2.6.3, December 23, 2026): nothing is typed, and it is no message of the user's.
/// </summary>
public static partial class OpenCodeWake
{
    /// <summary>The plugin's report, answered at once: <c>{"held": true}</c>, or <c>false</c> for a second OpenCode of the same pane.</summary>
    public const string State = "opencode.state";
    /// <summary>The plugin's open call, answered with <c>{"wake": {"session", "id", "pressed"}}</c> once there is a wake for it, however long that takes; <c>{}</c> for a link that is not the lead's.</summary>
    public const string Wait = "opencode.wait";
    /// <summary>The plugin's question right before it adds a wake's notice, <c>{"link", "id"}</c>, answered with <c>{"send": true}</c> while the wake still stands (<see cref="OpenCodeLink.MaySend"/>). Without that it sends nothing.</summary>
    public const string Send = "opencode.send";

    /// <summary>The plugin's folder under SicTerm's own.</summary>
    public const string PluginFolder = "Assets\\opencode";
    /// <summary>The option that marks SicTerm's entry in a list of plugins.</summary>
    internal const string Mark = "sicterm";

    /// <summary>How long after a wake its turn must have begun. It begins within a tenth of a second.</summary>
    public static readonly TimeSpan TakenWithin = TimeSpan.FromSeconds(15);
    /// <summary>How long the plugin may take to connect, after a launch or a connection that ended, before it counts as missing.</summary>
    public static readonly TimeSpan ConnectsWithin = TimeSpan.FromSeconds(60);

    /// <summary>The holds only this carrier knows, each the short fact that is shown.</summary>
    public const string PluginPending = "SicTerm's plugin in the lead's OpenCode has not connected yet",
        PluginMissing = "SicTerm's plugin in the lead's OpenCode is not connected",
        Unsupported = "this version of OpenCode lacks what a wake needs",
        NoPrompt = "no message has been sent in the lead since it started",
        Unloaded = "OpenCode unloaded the lead's folder after a rest, and SicTerm's plugin with it, until the lead's next message",
        LayerUnread = "the configuration in OPENCODE_CONFIG_CONTENT could not be read, so the lead was started with it as it is, without SicTerm's plugin and tools",
        FilesMissing = "the files of SicTerm's plugin for OpenCode are missing",
        Undone = "the last message in the lead was undone",
        TurnUnknown = "how the lead's last turn ended is not known",
        Unanswered = "OpenCode did not answer for the lead's session";

    /// <summary>
    /// The config layer <paramref name="layer"/> (<see cref="TeamLaunch.OpenCodeConfigContent"/>) with SicTerm's plugin at the end of its list, for a lead
    /// alone. The user's own stay, those of this layer and of OpenCode's files, which it adds up. As it is when <paramref name="folder"/> does not hold
    /// the plugin, or the layer cannot be read, or its list is none: the lead then starts without it, and wakes say why.
    /// </summary>
    /// <remarks>An entry of SicTerm's is taken out first: a SicTerm started from a lead's pane inherits that lead's layer, and OpenCode refuses the same plugin twice.</remarks>
    /// <param name="session">The session the lead is started with: until the user writes, it is the lead's if it has had a turn.</param>
    /// <param name="idleTimeoutSet">
    /// The user's own files say after how long a rest OpenCode unloads a folder's services (<see cref="IdleTimeoutSet"/>). With nothing said it does so after 60 minutes, the plugin
    /// with them, and loads them again only at the user's next step (OpenCode 2.6.3): the layer then says never.
    /// </param>
    public static OpenCodeLayer WithPlugin(string layer, string folder, string? session = null, bool idleTimeoutSet = false)
    {
        if (!File.Exists(Path.Combine(folder, "package.json")) || !File.Exists(Path.Combine(folder, "server.js"))) return new(layer, FilesMissing);
        if (TeamLaunch.OpenCodeConfig(layer) is not { } root) return new(layer, LayerUnread);
        if (root["plugins"] is null) root["plugins"] = new JsonArray();
        if (root["plugins"] is not JsonArray plugins) return new(layer, LayerUnread);
        TakeOut(plugins);
        var marks = new JsonObject { [Mark] = "lead" };
        if (session is not null && OpenCodeSessionIds.IsValid(session)) marks["session"] = session;
        plugins.Add(new JsonObject { ["package"] = Path.GetFullPath(folder), ["options"] = marks });
        if (root["experimental"] is null) root["experimental"] = new JsonObject();
        if (!idleTimeoutSet && root["experimental"] is JsonObject experimental && experimental[IdleTimeout] is null) experimental[IdleTimeout] = false;
        return new(root.ToJsonString(), null);
    }

    /// <summary>Takes SicTerm's own entries out of a list of plugins.</summary>
    internal static void TakeOut(JsonArray plugins)
    {
        foreach (var own in plugins.Where(item => item is JsonObject entry && entry["options"] is JsonObject options && options.ContainsKey(Mark)).ToList()) plugins.Remove(own);
    }

    private const string IdleTimeout = "location_idle_timeout";

    /// <summary>
    /// Whether one of the files OpenCode reads for a session in <paramref name="folder"/> says after how long a rest it unloads a folder's services. SicTerm's layer ranks above
    /// them all, so it says nothing of its own then. A file that names the setting and cannot be read here counts.
    /// </summary>
    public static bool IdleTimeoutSet(string folder, Func<string, string?> variable, string home)
    {
        ArgumentNullException.ThrowIfNull(variable);
        return ConfigFiles(folder, variable, home).Any(Sets);

        static bool Sets(string file)
        {
            try
            {
                if (!Hosts.WindowsFolders.MayLook(file) || !File.Exists(file) || File.ReadAllText(file) is not { } text || !text.Contains(IdleTimeout, StringComparison.Ordinal)) return false;
                return TeamLaunch.OpenCodeConfig(text) is not { } root || root["experimental"] is JsonObject experimental && experimental[IdleTimeout] is not null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Its own folder's, the one OPENCODE_CONFIG names, and those of the session's folder and all above it (OpenCode 2.6.3).</summary>
    private static IEnumerable<string> ConfigFiles(string folder, Func<string, string?> variable, string home)
    {
        string[] names = ["opencode.json", "opencode.jsonc"];
        var own = variable("OPENCODE_CONFIG_DIR") is { Length: > 0 } named ? named
            : Path.Combine(variable("XDG_CONFIG_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(home, ".config"), "opencode");
        foreach (var name in names) yield return Path.Combine(own, name);
        if (variable("OPENCODE_CONFIG") is { Length: > 0 } file) yield return Path.Combine(folder, file);
        for (var at = folder; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at))
            foreach (var name in names)
            {
                yield return Path.Combine(at, name);
                yield return Path.Combine(at, ".opencode", name);
            }
    }

    /// <summary>A report as it came over the pipe; null for one that is not the plugin's.</summary>
    /// <param name="process">The process it came from (<see cref="TeamCaller.Process"/>).</param>
    public static OpenCodeReport? Read(JsonObject parameters, int process)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (process <= 0 || !Enum.TryParse<OpenCodeSupport>(Word(parameters, "support"), ignoreCase: true, out var support) || !Enum.IsDefined(support)) return null;
        if (Word(parameters, "link") is not { } link || !LinkForm().IsMatch(link) || !Enum.TryParse<OpenCodeTurn>(Word(parameters, "turn"), ignoreCase: true, out var turn) || !Enum.IsDefined(turn)
            || parameters["asking"] is not JsonValue asked || !asked.TryGetValue<bool>(out var asking)) return null;
        (string, OpenCodeOutcome)? wake = parameters["wake"] is JsonObject given && Word(given, "id") is { } id && WakeMessage.IsId(id)
            && Enum.TryParse<OpenCodeOutcome>(Word(given, "outcome"), ignoreCase: true, out var outcome) && Enum.IsDefined(outcome) ? (id, outcome) : null;
        var error = Word(parameters, "error") is { } type && ErrorForm().IsMatch(type) ? type : null;
        return new(link, process, support, Word(parameters, "session") is { } session && OpenCodeSessionIds.IsValid(session) ? session : null, turn, error, asking, wake, new(At(parameters, "stopped"), At(parameters, "wrote")))
        {
            Looking = parameters["looking"] is JsonValue looks && looks.TryGetValue<bool>(out var looking) && looking
        };
    }

    /// <summary>A time in milliseconds, as OpenCode has them.</summary>
    private static DateTimeOffset? At(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<long>(out var at) && at is > 0 and < 253402300800000 ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null;

    /// <summary>The link a <see cref="Wait"/> names; null for none.</summary>
    public static string? LinkOf(JsonObject parameters) => Word(parameters, "link") is { } link && LinkForm().IsMatch(link) ? link : null;

    /// <summary>The answer to a <see cref="Wait"/>.</summary>
    public static JsonObject Answer(OpenCodeNotice? notice) => notice is null ? []
        : new() { ["wake"] = new JsonObject { ["session"] = notice.Session, ["id"] = notice.Id, ["pressed"] = notice.Pressed } };

    /// <summary>The wake a <see cref="Send"/> is about; null for none.</summary>
    public static string? WakeOf(JsonObject parameters) => Word(parameters, "id") is { } id && WakeMessage.IsId(id) ? id : null;

    [GeneratedRegex(@"\A[0-9a-f]{16}\z")] private static partial Regex LinkForm();
    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9._-]{0,63}\z")] private static partial Regex ErrorForm();

    private static string? Word(JsonObject node, string name) => node[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}

/// <summary>One open <see cref="OpenCodeWake.Wait"/> of the plugin's, held until there is a wake for it, or null when it is to end.</summary>
public sealed class OpenCodeWaiter
{
    private readonly TaskCompletionSource<OpenCodeNotice?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<OpenCodeNotice?> Answer => _answer.Task;
    internal bool Set(OpenCodeNotice? notice) => _answer.TrySetResult(notice);
}

/// <summary>
/// An OpenCode lead's carrier: SicTerm's plugin of one launch, as SicTerm sees it, by its last report, its open call, and the wake it was given. The process that is
/// connected keeps the link until its connection ends, and only one the pane itself runs may have it (<see cref="Prove"/>): an OpenCode started by
/// a command of the lead's, or of a sub-agent's, has the lead's variables too. Not thread-safe: the window's thread alone uses it.
/// </summary>
/// <param name="launchedAt">When the lead's pane was started.</param>
/// <param name="provider">Reads the provider of a session's last turn (<see cref="TeamBudget.ProviderOf"/>), off the window's thread.</param>
/// <param name="takenWithin"><see cref="OpenCodeWake.TakenWithin"/>, but for tests.</param>
public sealed class OpenCodeLink(DateTimeOffset launchedAt, Func<string, string?>? provider = null, Func<DateTimeOffset>? clock = null, TimeSpan? takenWithin = null) : IWakeCarrier
{
    /// <summary>How many wakes that were not taken may lie in OpenCode's queue at once. It lets no plugin take one back, so a second may go beside the first, and no third.</summary>
    public const int MostUntaken = 2;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly DateTimeOffset _launchedAt = launchedAt;
    private OpenCodeReport? _report;
    private OpenCodeWaiter? _waiter;
    /// <summary>Since when none has been connected.</summary>
    private DateTimeOffset _apart = launchedAt;
    /// <summary>The last wake given.</summary>
    private Given? _given;
    /// <summary>The wakes OpenCode took in and began no turn with, since a turn last ran.</summary>
    private readonly HashSet<string> _untaken = [];
    /// <summary>Each link looked at, and whether it is of the OpenCode the pane runs.</summary>
    private readonly Dictionary<(string Link, int Process), bool> _own = [];
    /// <summary>The plugin, one that hears what a wake needs, has named a session since the launch.</summary>
    private bool _told;
    /// <summary>The connection ended, and nothing was reported since.</summary>
    private bool _lost;
    /// <summary>The open call was answered with a wake, and the next one has not come yet.</summary>
    private bool _answered;
    /// <summary>The session the pane left, as its title tells, and whether the title names one.</summary>
    private volatile string? _left;
    private bool _named;

    /// <param name="stands">Whether what the wake was decided from still holds.</param>
    /// <param name="became">Told what became of it.</param>
    private sealed class Given(string id, Func<bool> stands, Action<WakeState> became)
    {
        public string Id { get; } = id;
        public Func<bool> Stands { get; } = stands;
        /// <summary>The plugin asked whether it may go and was told yes: without that it sends nothing.</summary>
        public bool Allowed { get; set; }
        /// <summary>The plugin's first word of it.</summary>
        public TaskCompletionSource<OpenCodeOutcome> Said { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>A turn ran since.</summary>
        public bool Ran { get; set; }
        /// <summary>What became of it was told, or nothing was sent.</summary>
        public bool Over { get; private set; }

        public void Tell(WakeState state)
        {
            Over = true;
            became(state);
        }

        public void NotSent(OpenCodeOutcome why)
        {
            Over = true;
            Said.TrySetResult(why);
        }
    }

    /// <summary>Why the lead was started without the plugin (<see cref="OpenCodeLayer.Without"/>); null when it has it.</summary>
    public string? Without { get; set; }

    /// <summary>The session of the lead's last prompt; null while it is not known.</summary>
    public string? Session => _report?.Session;

    /// <summary>When the last report came.</summary>
    private DateTimeOffset _saidAt;

    /// <summary>
    /// Whether the plugin leaves word of the conversation the lead is in, for whether a sub-agent is still its own (<see cref="TeamRejoin"/>). It is given the time to connect;
    /// without the plugin, or before the lead's first prompt in a session that never had one, what was typed is all there is to go by. Once it has named one it stays the one to
    /// ask: gone since, it leaves the conversation unknown (<see cref="SessionSince"/>), and not as it was.
    /// </summary>
    public bool Tells => _told || Without is null && (_report is { } said ? said is { Support: OpenCodeSupport.Ok, Session: not null } : _clock() - _launchedAt < OpenCodeWake.ConnectsWithin);

    /// <summary>
    /// The session the lead is in by the plugin's word, which alone comes from the pane's own OpenCode (<see cref="Report"/>). Null while there is none since the user last
    /// <paramref name="submitted"/> a line there: it may have been /new, of which only the next prompt tells. Null too from the end of the plugin's connection until it names the
    /// session again: meanwhile nothing tells of another.
    /// </summary>
    public string? SessionSince(DateTimeOffset? submitted) => submitted is { } at && _saidAt < at || Lost || _report is { Support: not OpenCodeSupport.Ok } ? null : Session;

    /// <summary>The plugin is not connected: its connection ended, or the call that follows a wake at once did not come.</summary>
    private bool Lost => _lost || _answered && _clock() - _apart >= NextCallWithin;

    /// <summary>How long after a wake the plugin's next open call may take. It opens it at once.</summary>
    private static readonly TimeSpan NextCallWithin = TimeSpan.FromSeconds(5);

    /// <summary>The provider of the conversation the lead is in, as it was last read; null while it is not known. What was read of another one says nothing of it.</summary>
    public string? Model => Conversation is { } now && _provided.Session == now ? _provided.Model : null;
    private (string? Session, string? Model) _provided;

    /// <summary>Whether <paramref name="link"/> of <paramref name="process"/> is of the OpenCode the pane runs; null while that was not looked at.</summary>
    public bool? Owns(string link, int process) => _own.TryGetValue((link, process), out var own) ? own : null;

    /// <summary>What was found of <paramref name="process"/>, which has <paramref name="link"/> (<see cref="Limits.PaneOrigin.RunsIn(int, int)"/>): only one the pane itself runs may have the link.</summary>
    public void Prove(string link, int process, bool own) => _own[(link, process)] = own;

    /// <summary>
    /// The title OpenCode gives the terminal: "OC | session", or "OpenCode" alone at its start page and for a session without a name yet. From the first to the second the
    /// pane left its session, as by /new. Another name is no sign for sure: it may be the session's new one.
    /// </summary>
    public void Titled(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        if (title.StartsWith("OC | ", StringComparison.Ordinal)) (_named, _left) = (true, null);
        else if (title == "OpenCode" && _named) (_named, _left) = (false, Session);
    }

    /// <summary>
    /// <see cref="Session"/>, unless the pane has left it, or the plugin is not there to tell of another (<see cref="SessionSince"/>). A line the user submitted leaves it as it is: many are no
    /// prompt, and of one that is the plugin tells at once.
    /// </summary>
    public string? Conversation => SessionSince(null) is { } session && session != _left ? session : null;

    public bool TellsConversation => Without is null;

    public LeadUser User => _report?.User ?? default;

    /// <summary>A report reached SicTerm. False for one of a process the pane does not run, or of another while the lead's is connected.</summary>
    public bool Report(OpenCodeReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (Owns(report.Link, report.Process) != true || _waiter is not null && _report is { } held && (held.Link, held.Process) != (report.Link, report.Process)) return false;
        (_report, _saidAt, _lost) = (report, _clock(), false);
        _told |= report is { Support: OpenCodeSupport.Ok, Session: not null };
        // Whatever turn runs now takes with it what OpenCode still had queued.
        if (report.Turn == OpenCodeTurn.Working) _untaken.Clear();
        if (_given is not { } given) return true;
        given.Ran |= report.Turn == OpenCodeTurn.Working;
        if (report.Wake is not { } wake || wake.Id != given.Id) return true;
        switch (wake.Outcome)
        {
            case OpenCodeOutcome.Received:
                break;
            case OpenCodeOutcome.Refused or OpenCodeOutcome.Unanswered:
                given.NotSent(wake.Outcome);
                break;
            case OpenCodeOutcome.Taken:
                // It may have been given up on, and every later report says it again: only news is news to who is told.
                _untaken.Remove(given.Id);
                given.Said.TrySetResult(wake.Outcome);
                given.Tell(WakeState.Taken);
                _given = null;
                break;
            case OpenCodeOutcome.Failed:
                _untaken.Remove(given.Id);
                given.Said.TrySetResult(wake.Outcome);
                if (!given.Over) given.Tell(WakeState.NotTaken);
                break;
            default:
                given.Allowed = true;
                given.Said.TrySetResult(wake.Outcome);
                // Queued behind a turn that the user then stopped, it waits there for their next message.
                if (given is { Ran: true, Over: false } && report.Turn == OpenCodeTurn.Stopped)
                {
                    _untaken.Add(given.Id);
                    given.Tell(WakeState.Stopped);
                }
                break;
        }
        return true;
    }

    /// <summary>The plugin's open call: held, the one before it ended. Null when it is not the link's, or comes from another process than the link's reports.</summary>
    public OpenCodeWaiter? Wait(string link, int process)
    {
        if (_report is not { } report || (report.Link, report.Process) != (link, process)) return null;
        _waiter?.Set(null);
        _answered = false;
        return _waiter = new();
    }

    /// <summary>The open call's connection ended: OpenCode has gone, or its plugin connects again. True when it was the one that waited.</summary>
    public bool Gone(OpenCodeWaiter waiter)
    {
        if (_waiter != waiter) return false;
        (_waiter, _apart, _lost) = (null, _clock(), true);
        return true;
    }

    /// <summary>Ends the open call: the lead closes or has exited.</summary>
    public void End()
    {
        _waiter?.Set(null);
        (_waiter, _report) = (null, null);
    }

    /// <summary>What holds a wake by the plugin; null for nothing. Its order is <see cref="IWakeCarrier.HoldsAsync"/>'s.</summary>
    public WakeHold? Holds()
    {
        if (Without is { } without) return new(without);
        if (_report?.Support == OpenCodeSupport.Unloaded) return new(OpenCodeWake.Unloaded);
        if (_waiter is null || _report is not { } report) return new(_clock() - _apart < OpenCodeWake.ConnectsWithin ? OpenCodeWake.PluginPending : OpenCodeWake.PluginMissing);
        if (report.Support != OpenCodeSupport.Ok) return new(OpenCodeWake.Unsupported);
        if (report.Session is null) return new(_told || report.Looking ? WakeReason.UnverifiedSession : OpenCodeWake.NoPrompt);
        if (Conversation is null) return new(WakeReason.UnverifiedSession);
        if (_untaken.Count >= MostUntaken) return new(WakeReason.NotTaken);
        if (report.Asking) return new(WakeReason.Blocked);
        return report.Turn switch
        {
            OpenCodeTurn.Idle => null,
            // The user's click goes over it, and OpenCode begins a turn.
            OpenCodeTurn.Stopped => new(WakeReason.Stopped, Caution: true),
            OpenCodeTurn.Undone => new(OpenCodeWake.Undone),
            OpenCodeTurn.Error => new(report.Error is { } type && QuotaSignals.OpenCodeQuotaErrors.Contains(type) ? WakeReason.LeadQuota : WakeReason.LeadError),
            OpenCodeTurn.Working => new(WakeReason.Working),
            _ => new(OpenCodeWake.TurnUnknown)
        };
    }

    /// <summary>How long the plugin's look at a prompt is waited for. OpenCode answers it at once.</summary>
    private static readonly TimeSpan LookWithin = TimeSpan.FromSeconds(2);

    public async Task<WakeHold?> HoldsAsync(CancellationToken launch)
    {
        // ls may come in that moment, in a turn like any other: that the session is not known then is no answer to it.
        var since = System.Diagnostics.Stopwatch.StartNew();
        while (since.Elapsed < LookWithin && _waiter is not null && _report is { Looking: true }) await Task.Delay(50, launch);
        // The plan a budget is of is that of the session's provider, which its last turn names. It matters to a wake that may go, and to ls, which asks in a turn whether one may after it.
        if (Holds() is { Reason: not (WakeReason.Working or WakeReason.Blocked) } || provider is null || Session is not { } session) return Holds();
        var found = await Task.Run(() => provider(session), launch);
        if (Session != session) return new(WakeReason.Working);
        _provided = (session, found is { Length: > 0 } ? found + "/" : null);
        return Holds();
    }

    public async Task<string?> WakeAsync(WakeMessage wake, Func<bool> still, Action<WakeState> became)
    {
        ArgumentNullException.ThrowIfNull(wake);
        ArgumentNullException.ThrowIfNull(still);
        if (Holds() is { } hold && !(wake.Pressed && hold.Caution) || !still() || !_waiter!.Set(new(Session!, wake.Id, wake.Pressed))) return WakeReason.EvidenceChanged;
        (_waiter, _apart, _answered) = (null, _clock(), true);
        var session = Session;
        var given = _given = new(wake.Id, () => Conversation == session && still(), became);
        _ = GiveUpAsync(given);
        return await given.Said.Task switch
        {
            // What stands against it is in the plugin's report, and holds the next one.
            OpenCodeOutcome.Refused => WakeReason.EvidenceChanged,
            OpenCodeOutcome.Unanswered => OpenCodeWake.Unanswered,
            _ => null
        };
    }

    /// <summary>
    /// The plugin's question right before it adds a wake's notice (<see cref="OpenCodeWake.Send"/>): whether the wake still stands, by everything it was decided from. Its look at the
    /// session may have taken a while, and meanwhile Direct may be off, or the user may have gone on to another conversation.
    /// </summary>
    public bool MaySend(string link, int process, string wake) =>
        _report is { } report && (report.Link, report.Process) == (link, process) && _given is { Over: false } given && given.Id == wake && given.Stands() && (given.Allowed = true);

    /// <summary>Until the plugin was told that it may go, nothing was sent, and nothing is from here on: its results are free at once. After that OpenCode has it, and lets no plugin take one back.</summary>
    public void TakeBack()
    {
        if (_given is { Over: false, Allowed: false } given) given.NotSent(OpenCodeOutcome.Refused);
    }

    /// <summary>
    /// <see cref="OpenCodeWake.TakenWithin"/> is over with no word of the wake's turn. One the plugin did not ask for (<see cref="MaySend"/>) was not sent, and is not from here on. Else
    /// OpenCode has it, or may, and it is not given again, though one for other results may go (<see cref="MostUntaken"/>). It never arrived when the plugin, connected again, knows
    /// nothing of it. While the plugin has it and still looks at the session, nothing is decided: it says within its own time what came of that.
    /// </summary>
    private async Task GiveUpAsync(Given given)
    {
        do await Task.Delay(takenWithin ?? OpenCodeWake.TakenWithin);
        while (!given.Over && _waiter is not null && _report?.Wake == (given.Id, OpenCodeOutcome.Received));
        if (given.Over) return;
        if (!given.Allowed || _waiter is not null && _report?.Wake?.Id != given.Id)
        {
            given.NotSent(OpenCodeOutcome.Refused);
            return;
        }
        _untaken.Add(given.Id);
        given.Said.TrySetResult(OpenCodeOutcome.Sent);
        given.Tell(WakeState.NotTaken);
    }
}
