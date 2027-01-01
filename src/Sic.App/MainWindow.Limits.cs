using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Appearance;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions.Runtime;

namespace Sic.App;

/// <summary>
/// The agents' plan limits in the status bar (docs/decisions/usage-limits.md): one group per plan while a pane
/// that draws on it runs, and for an hour after the last one closed, when nothing is read for it (PlanLinger),
/// behind the marks of those panes' agents and the plan's name, then each window as a label, a 30 px
/// meter with a tick at the share of the window's time passed, and the share used. Only the meter is coloured: on pace, ahead
/// of pace, near the limit (UsageLimits.State), in the theme's own hues lifted to 3:1 on the bar (Theme.Limit*). Claude Code
/// draws on the Claude plan; Codex on the ChatGPT plan, and so does OpenCode when set to it (ChatGptPlan). The readings are the
/// agents' own: Claude Code's status line, which SIC is for the panes it starts (ClaudeStatusLine), and Codex's session logs.
/// Grok reports its plan and billing terms through <c>grok usage</c>.
/// Antigravity's agy draws on its Google plan's Gemini group, read from agy's status line as
/// Claude Code's is (AgyStatusLine). A plan that reports more than one pool (Antigravity's Gemini and other models; any window
/// Claude Code reports beyond the plan-wide two) shows the pool in use on the bar, and every pool in a flyout opened by
/// clicking the group. A group has no tooltip, which would cover that flyout: the flyout says when each window resets.
/// </summary>
internal sealed partial class MainWindow
{
    private const string ClaudePlan = "claude", ChatGptPlanId = "chatgpt", GeminiPlan = "gemini", GrokPlan = "grok";
    /// <summary>The agents that can draw on a plan's limits; a pane of another agent never starts the timer.</summary>
    private static readonly string[] LimitAgents = ["agy", "claude", "codex", "grok", "opencode"];
    private static readonly Dictionary<string, string> LimitNames = new() { [ClaudePlan] = "Claude", [ChatGptPlanId] = "ChatGPT", [GeminiPlan] = "Gemini", [GrokPlan] = "Grok" };
    /// <summary>
    /// The plan of the agents in a distribution: its login there is its own, so its reading is never this PC's nor another distribution's,
    /// and its group stands beside theirs under the distribution's name. This is the id of a plan its status lines tell; one that an agent
    /// there tells of itself is that agent's alone (<see cref="HostPlanSource"/>).
    /// </summary>
    private static string PlanOn(HostTarget host, string plan) => HostPlanSource.PlanId(host, plan);
    private static (HostTarget? Host, string Plan) PlanOf(string id) => HostPlanSource.Parse(id) is var (host, _, plan) ? (host, plan) : (null, id);
    /// <summary>The plan's name, with its host.</summary>
    private static string LimitName(string id) => PlanOf(id) is var (host, plan) ? HostLabels.Named(LimitNames[plan], host) : id;
    /// <summary>The file of each plan a distribution's status lines tell, among its readings (<see cref="HostReadings"/>).</summary>
    private static readonly (string Plan, string FileName)[] HostPlanFiles = [(ClaudePlan, ClaudeStatusLine.ReadingFile), (GeminiPlan, AgyStatusLine.ReadingFile)];
    /// <summary>The meter's width; the fill and the tick are placed on it.</summary>
    private const double MeterWidth = 30;
    /// <summary>How often the readings are read again and the meters redrawn: the time passed moves the tick, and Codex says nothing when it writes.</summary>
    private static readonly TimeSpan LimitsInterval = TimeSpan.FromSeconds(20);
    /// <summary>How often Grok is asked for usage while a pane on the plan runs, including after a failed request.</summary>
    private static readonly TimeSpan UsageCommandInterval = TimeSpan.FromMinutes(5);
    /// <summary>Below this width the status bar drops the plans' names and the history line, so the meters and numbers stay.</summary>
    private const double CompactStatusWidth = 900;

    /// <summary>The kept readings by plan; the smoke sets its own.</summary>
    internal readonly Dictionary<string, LimitReading> _limitReadings = new(StringComparer.Ordinal);
    /// <summary>When this run began: a reading made before it is drawn grey, its number dimmed, until the plan is read again.</summary>
    internal readonly DateTimeOffset _limitsSince = DateTimeOffset.UtcNow;
    private StackPanel _limitsPanel = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _limitsTimer;
    private FileSystemWatcher? _limitsWatcher;
    private bool _limitsReading;
    private string _limitPanesShown = "";
    private bool _statusCompact;
    /// <summary>Whether the ChatGPT plan has been seen on this PC: a kept reading, or a Codex log carrying it.</summary>
    private bool _chatGptSeen;
    /// <summary>
    /// The provider of each OpenCode session a pane runs, as last read from its home's database; by the pane's home
    /// and session (<see cref="Sic.Core.Agents.LocalAgents.SessionKey"/>), as each home has a database of its own.
    /// </summary>
    private readonly Dictionary<string, string?> _openCodeProviders = new(StringComparer.Ordinal);

    /// <summary>
    /// The plans in use and the agents drawing on each, in the order shown (Claude, then ChatGPT; Codex, OpenCode within
    /// it), from the running panes and what the last refresh learned of OpenCode's providers. None while the setting is off.
    /// The bar shows these and the ones that linger (<see cref="LimitPlansShown"/>).
    /// </summary>
    internal IReadOnlyList<(string Plan, IReadOnlyList<string> Agents)> LimitPlansRunning()
    {
        if (!_preferences.ShowUsageLimits) return [];
        var running = AllPanes.Where(pane => pane.IsRunning).Select(pane => (Tool: LocalToolOf(pane.Descriptor), Agent: AgentInPane(pane.Descriptor), pane.Descriptor.SessionId)).ToList();
        bool Runs(string tool) => running.Any(pane => pane.Tool == tool);
        var plans = new List<(string, IReadOnlyList<string>)>();
        if (Runs("claude")) plans.Add((ClaudePlan, ["claude"]));
        var chatGpt = new List<string>();
        if (Runs("codex")) chatGpt.Add("codex");
        if (_chatGptSeen && running.Any(pane => pane.Tool == "opencode" && pane.Agent is { } openCode && pane.SessionId is { } id
            && _openCodeProviders.GetValueOrDefault(Sic.Core.Agents.LocalAgents.SessionKey(openCode, id)) == ChatGptPlan.OpenCodeProvider)) chatGpt.Add("opencode");
        if (chatGpt.Count > 0) plans.Add((ChatGptPlanId, chatGpt));
        if (Runs("agy")) plans.Add((GeminiPlan, ["agy"]));
        if (Runs("grok") && LocalAgentOf("grok") is { IsOn: true } && _limitReadings.GetValueOrDefault(GrokPlan)?.Long?.ResetsAt > DateTimeOffset.UtcNow) plans.Add((GrokPlan, ["grok"]));
        // Claude Code's and Antigravity's come from their status lines there; another plan shows once there is a reading of it (MainWindow.HostUsage.cs).
        foreach (var there in AllPanes.Where(pane => pane.IsRunning && pane.Descriptor.Host is not null).GroupBy(pane => pane.Descriptor.Host!).OrderBy(group => group.Key.Name, StringComparer.OrdinalIgnoreCase))
        {
            var saved = there.Select(pane => pane.Descriptor).ToList();
            foreach (var (plan, tool) in new[] { (ClaudePlan, "claude"), (GeminiPlan, "agy") })
                if (saved.Any(pane => ToolOfAgent(pane.AgentId) == tool)) plans.Add((PlanOn(there.Key, plan), [tool]));
            plans.AddRange(HostGroupsOf(saved));
        }
        return plans;
    }

    private readonly PlanLinger _planLinger = new();

    /// <summary>The plans on the bar: those in use, and those a pane drew on within the hour, of which nothing is read.</summary>
    private IReadOnlyList<(string Plan, IReadOnlyList<string> Agents)> LimitPlansShown() =>
        _planLinger.Shown(_preferences.ShowUsageLimits, LimitPlansRunning(), id => _limitReadings.GetValueOrDefault(id), LingerAllowed);

    /// <summary>Whether a plan no running pane draws on may show: not one of a distribution turned off, nor Grok's once Grok is.</summary>
    private bool LingerAllowed(string id)
    {
        var (host, plan) = PlanOf(id);
        return HostOn(host) && (plan != GrokPlan || (host is null ? LocalAgentOf("grok") is { IsOn: true } : _preferences.Agents.Any(agent => agent is { ToolId: "grok", IsOn: true } && agent.Host == host)));
    }

    /// <summary>The reading the bar and its flyout show of a plan.</summary>
    private LimitReading? ShownReading(string id) => _planLinger.Reading(id, plan => _limitReadings.GetValueOrDefault(plan));

    /// <summary>
    /// A distribution's status line spoke, over its bridge: its plan's windows, and its session's context window for the pane it runs in. One
    /// from the pane's own agent that names another session has moved on there, as <see cref="ContextWrittenAsync"/> has it on this PC.
    /// </summary>
    private void TakeHostReading(HostTarget host, HostReading reading)
    {
        if (!_preferences.ShowUsageLimits) return;
        if (reading.Limits is { } limits)
        {
            var id = PlanOn(host, reading.Tool == "claude" ? ClaudePlan : GeminiPlan);
            var before = _limitReadings.GetValueOrDefault(id);
            _limitReadings[id] = UsageLimits.Latest(before, limits)!;
            if (!SameBar(before, _limitReadings[id])) RenderLimits();
        }
        // A session may be named before there is any number of it, as after /clear.
        if ((reading.Context?.SessionId ?? reading.Session) is not { } session || AllPanes.FirstOrDefault(item => item.Descriptor.Id == reading.Pane) is not { IsRunning: true } pane
            || pane.Descriptor.Host != host || ToolOfAgent(pane.Descriptor.AgentId) != reading.Tool) return;
        // Under way a moment, in which the user may have submitted something.
        if (reading.IsPaneAgent) pane.Proof.Proved(session, DateTimeOffset.UtcNow.AddSeconds(-2));
        if (reading.IsPaneAgent && !string.Equals(pane.Descriptor.SessionId, session, StringComparison.OrdinalIgnoreCase))
        {
            if (pane.Descriptor.SessionId is not null) FollowSession(pane, session);
            else if (_preferences.Agents.FirstOrDefault(agent => agent.Id == pane.Descriptor.AgentId) is { } agent) LinkCreated(pane, agent, session);
            _ = RefreshHistoryAfterCurrentAsync();
            // The number of the session it left goes.
            if (reading.Context is null) _ = RefreshContextAsync(session);
        }
        if (reading.Context is { } context && string.Equals(pane.Descriptor.SessionId, session, StringComparison.OrdinalIgnoreCase)) pane.ShowContext(context);
    }

    /// <summary>The readings kept of the distributions whose agents run now, for a group to show before its status line speaks again.</summary>
    private async Task ReadHostLimitsAsync()
    {
        var hosts = AllPanes.Where(pane => pane.IsRunning).Select(pane => pane.Descriptor.Host).OfType<HostTarget>().Distinct().ToArray();
        if (hosts.Length == 0 || !_preferences.ShowUsageLimits) return;
        var own = KeptHostPlans();
        var kept = await Task.Run(() => hosts.SelectMany(host => HostPlanFiles.Select(plan => (Id: PlanOn(host, plan.Plan), Reading: _bridges.Readings.ReadLimits(host, plan.FileName))))
            .Concat(own.Select(item => (item.Id, Reading: item.Read()))).Where(item => item.Reading is not null).ToList());
        // One answered for since has the last word, which may be that nothing kept counts.
        kept.RemoveAll(item => _hostPlansAnswered.Contains(item.Id));
        if (_closing || kept.Count == 0) return;
        foreach (var (id, reading) in kept) _limitReadings[id] = UsageLimits.Latest(_limitReadings.GetValueOrDefault(id), reading)!;
        RenderLimits();
    }

    /// <summary>The running panes of the agents that can draw on a plan, with their sessions: what decides whether the groups need another look.</summary>
    private string LimitPanesKey() => !_preferences.ShowUsageLimits ? "" : string.Join(",", AllPanes
        .Where(pane => pane.IsRunning && LimitAgents.Contains(ToolOfAgent(pane.Descriptor.AgentId)))
        .Select(pane => pane.Descriptor.AgentId + ":" + pane.Descriptor.SessionId + "@" + pane.Descriptor.HistoryDirectory).Order(StringComparer.Ordinal));

    /// <summary>The groups' panel, at the bar's right end.</summary>
    private StackPanel BuildLimitsPanel() => _limitsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>
    /// Called with every status update: when the running panes that can draw on a plan change, the groups are redrawn at once
    /// from what is known and the readings are read again; the timer and the watchers run while any runs, and rest, with the
    /// watchers disposed, while none does, but that the timer goes on drawing, and reading nothing, until no plan lingers.
    /// </summary>
    private void FollowLimits()
    {
        FollowCompactions();
        var key = LimitPanesKey();
        if (key == _limitPanesShown) return;
        _limitPanesShown = key;
        ForgetHostAccounts();
        RenderLimits();
        _ = ReadHostLimitsAsync();
        // The context meters follow the same changes, at once rather than after the sweep: a
        // pane that started reads its session's reading, one that exited loses its meter, and the setting turned off takes them all away.
        _ = RefreshContextAsync();
        if (key.Length == 0)
        {
            if (!_planLinger.Lingers) _limitsTimer?.Stop();
            _limitsPaused = false;
            StopWatching();
            return;
        }
        WatchReadings();
        if (_limitsTimer is null)
        {
            _limitsTimer = DispatcherQueue.CreateTimer();
            _limitsTimer.Interval = LimitsInterval;
            // Nothing reads the bar in the tray or minimized: the tick waits, and the window's return runs the sweep it skipped (ResumeLimits).
            _limitsTimer.Tick += async (_, _) => { if (_limitPanesShown.Length == 0) { DrawLingering(); return; } if (!WindowShown) { _limitsPaused = true; return; } await RefreshLimitsAsync(); };
        }
        if (!_limitsTimer.IsRunning) _limitsTimer.Start();
        // The meters were read just now; the sweep reads the plans alone.
        _ = RefreshLimitsAsync(context: false);
    }

    /// <summary>
    /// The timer's tick while no pane draws on a plan: the bar is drawn again from the readings there are, so a window's reset and the end of a
    /// plan's hour show, and the timer rests once nothing lingers. The tour's sample meters stay.
    /// </summary>
    private void DrawLingering()
    {
        if (TourRunning) return;
        RenderLimits();
        if (!_planLinger.Lingers) _limitsTimer?.Stop();
    }

    /// <summary>Whether the window is on screen at all: shown, and not minimized. A tab or another window in front still counts.</summary>
    private bool WindowShown => AppWindow.IsVisible && AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
    /// <summary>Set by a tick that found the window hidden; the next time it is in view, the sweep runs at once.</summary>
    private bool _limitsPaused;

    /// <summary>The sweep a hidden window's ticks skipped, run as the window comes back (RefreshInView).</summary>
    private void ResumeLimits()
    {
        if (!_limitsPaused || !WindowShown || _limitsTimer is not { IsRunning: true }) return;
        _limitsPaused = false;
        _ = RefreshLimitsAsync();
    }

    /// <summary>Whether a pane runs that draws on the ChatGPT plan, or may (<see cref="ChatGptPlan.MayBeInUse"/>), by the providers the sweep has read.</summary>
    private bool ChatGptWanted() => ChatGptPlan.MayBeInUse(AllPanes.Where(pane => pane.IsRunning)
        .Select(pane => (LocalToolOf(pane.Descriptor), ProviderIn(_openCodeProviders, AgentInPane(pane.Descriptor), pane.Descriptor.SessionId))));

    /// <summary>The provider <paramref name="providers"/> has of an OpenCode pane's session; null while it is not known.</summary>
    private static string? ProviderIn(Dictionary<string, string?> providers, Sic.Core.Agents.AgentDefinition? agent, string? session) =>
        agent is not null && session is not null ? providers.GetValueOrDefault(Sic.Core.Agents.LocalAgents.SessionKey(agent, session)) : null;

    /// <summary>
    /// The watchers that bring a reading as it is written: Claude's status line writes the plan's reading and the session's
    /// context after each reply (and with each message update while Claude works, as often as every 300 ms), and Codex appends
    /// to its rollout as a response streams. Each watcher reads only what was written and redraws only what changed; the sweep
    /// of every plan and every pane stays with the timer and with changes to the panes drawing on a plan (FollowLimits).
    /// </summary>
    private void WatchReadings()
    {
        if (_closing) return;
        if (_limitsWatcher is null)
        {
            try
            {
                var folder = ClaudeStatusLine.LimitsFolder(_options.DataDirectory);
                Directory.CreateDirectory(folder);
                // Claude's reading and Antigravity's, each a file of its own; the settings files beside them are not readings.
                _limitsWatcher = new FileSystemWatcher(folder, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
                void Changed(object? sender, FileSystemEventArgs args)
                {
                    var name = Path.GetFileName(args.FullPath);
                    if (string.Equals(name, ClaudeStatusLine.ReadingFile, StringComparison.OrdinalIgnoreCase)) DispatcherQueue.TryEnqueue(async () => await RefreshPlanReadingAsync(ClaudePlan));
                    else if (string.Equals(name, AgyStatusLine.ReadingFile, StringComparison.OrdinalIgnoreCase)) DispatcherQueue.TryEnqueue(async () => await RefreshPlanReadingAsync(GeminiPlan));
                }
                _limitsWatcher.Changed += Changed; _limitsWatcher.Created += Changed; _limitsWatcher.Renamed += (sender, args) => Changed(sender, args);
                _limitsWatcher.EnableRaisingEvents = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Diagnostics.Log("usage limits: the limits folder cannot be watched: " + exception.Message);
            }
        }
        WatchContextReadings();
        WatchCodexRollouts();
    }

    /// <summary>Disposes the watchers while no pane draws on a plan; <see cref="WatchReadings"/> makes them again.</summary>
    private void StopWatching()
    {
        _limitsWatcher?.Dispose(); _limitsWatcher = null;
        _contextWatcher?.Dispose(); _contextWatcher = null;
        _codexWatcher?.Dispose(); _codexWatcher = null; _codexWatchedFolder = null;
        _codexWatchDebounce?.Stop();
    }

    /// <summary>
    /// One plan's kept reading alone, Claude's or Antigravity's, as its status line wrote it: kept when newer, drawn only when its
    /// windows changed, since the line runs with every message update and most of its writes repeat the windows with a later time.
    /// Nothing else is read.
    /// </summary>
    private async Task RefreshPlanReadingAsync(string plan)
    {
        if (_closing || !_preferences.ShowUsageLimits) return;
        var data = _options.DataDirectory;
        var reading = await Task.Run(() => plan == GeminiPlan ? AgyStatusLine.Read(data) : ClaudeStatusLine.Read(data));
        if (_closing || reading is null) return;
        var kept = _limitReadings.GetValueOrDefault(plan);
        var latest = UsageLimits.Latest(kept, reading)!;
        _limitReadings[plan] = latest;
        if (kept is null || !SameBar(kept, latest)) RenderLimits();
        if (plan == GeminiPlan) _ = ReadAgyGroupsWhenWantedAsync(latest);
    }

    private DateTimeOffset _grokUsageAsked = DateTimeOffset.MinValue;
    private int _grokUsageFailures;

    /// <summary>Show the kept window while Grok answers. A failed request leaves that reading intact.</summary>
    private async Task RefreshGrokUsageAsync(Sic.Core.Agents.AgentDefinition grok, DateTimeOffset now)
    {
        var interval = _grokUsageFailures >= 3 ? TimeSpan.FromMinutes(30) : UsageCommandInterval;
        if (now - _grokUsageAsked < interval) return;
        _grokUsageAsked = now;
        try
        {
            var data = _options.DataDirectory;
            if (!_limitReadings.ContainsKey(GrokPlan) && await Task.Run(() => GrokUsage.Read(data, now)) is { } kept)
            {
                _limitReadings[GrokPlan] = kept;
                if (!_closing) RenderLimits();
            }
            if (_closing || !_preferences.ShowUsageLimits || !AgentOn(grok.Id) || !AllPanes.Any(pane => pane.IsRunning && LocalToolOf(pane.Descriptor) == "grok")) return;
            var executable = Path.IsPathFullyQualified(grok.Executable) ? grok.Executable : _detection.GetValueOrDefault(grok.Id)?.Path ?? grok.Executable;
            var reading = await Task.Run(() => GrokUsage.RunAsync(grok, executable, Diagnostics.Log));
            if (reading is null) { _grokUsageFailures++; return; }
            _grokUsageFailures = 0;
            if (_closing) return;
            _limitReadings[GrokPlan] = reading;
            RenderLimits();
            await Task.Run(() => GrokUsage.Write(data, reading));
        }
        catch (Exception exception)
        {
            Diagnostics.Log("usage limits: Grok refresh failed: " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    private const string AgyGroupsLog = "usage limits: Antigravity's quota groups";
    /// <summary>When agy was last asked for its quota groups; asked again an hour later at the soonest, whatever the answer.</summary>
    private DateTimeOffset _agyGroupsAsked = DateTimeOffset.MinValue;
    private bool _agyGroupsAsking;
    private static readonly TimeSpan AgyGroupsRetry = TimeSpan.FromHours(1);

    /// <summary>
    /// The names of Antigravity's quota pools (AgyQuotaGroups): when none are kept, they are a day old, or the reading has a pool
    /// none names, <c>agy usage --json</c> is run once, off the window's thread, and its groups are kept in antigravity.json and
    /// drawn. Only for agy's own home, the one it always uses: the smoke's fixture home never asks the user's account. A run that
    /// fails leaves the keys' own names (Gemini, Other models).
    /// </summary>
    private async Task ReadAgyGroupsWhenWantedAsync(LimitReading? reading)
    {
        if (_closing || _agyGroupsAsking || !_preferences.ShowUsageLimits || DateTimeOffset.UtcNow - _agyGroupsAsked < AgyGroupsRetry) return;
        if (LocalAgentOf("agy") is not { } agy
            || !string.Equals(Path.TrimEndingDirectorySeparator(agy.HistoryDirectory), Path.TrimEndingDirectorySeparator(AgyStatusLine.Home()), StringComparison.OrdinalIgnoreCase)
            || _detection.GetValueOrDefault(agy.Id)?.Path is not { } executable || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
        var data = _options.DataDirectory;
        _agyGroupsAsking = true;
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!await Task.Run(() => AgyStatusLine.GroupsWanted(AgyStatusLine.ReadGroups(data), reading, now))) return;
            _agyGroupsAsked = now;
            var groups = await Task.Run(() => AskAgyForGroups(executable, data));
            Diagnostics.Log(AgyGroupsLog + (groups is null ? ": none read" : ": " + string.Join(", ", groups.Groups.Select(group => group.Name + " (" + string.Join("/", group.Pools) + ")"))));
            if (_closing || groups is null) return;
            // The reading again, named; its time is unchanged, so it replaces the kept one only by being as new.
            if (await Task.Run(() => AgyStatusLine.Read(data)) is { } named && _limitReadings.GetValueOrDefault(GeminiPlan) is { } kept && named.ReadAt >= kept.ReadAt && !_closing)
            {
                _limitReadings[GeminiPlan] = named;
                if (!SameBar(kept, named)) RenderLimits();
            }
        }
        finally { _agyGroupsAsking = false; }
    }

    /// <summary>Runs <c>agy usage --json</c> without a window, for 20 seconds at most, and keeps the groups it lists; null when it gives none.</summary>
    private static AgyQuotaGroups? AskAgyForGroups(string executable, string data)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8, WorkingDirectory = data
            };
            start.ArgumentList.Add("usage");
            start.ArgumentList.Add("--json");
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(20_000))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                Diagnostics.Log(AgyGroupsLog + ": agy usage did not answer in 20 seconds");
                return null;
            }
            var groups = AgyStatusLine.ParseUsage(output.GetAwaiter().GetResult(), DateTimeOffset.UtcNow);
            if (groups is not null) AgyStatusLine.WriteGroups(data, groups);
            return groups;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Diagnostics.Log(AgyGroupsLog + ": " + exception.Message);
            return null;
        }
    }

    /// <summary>
    /// Whether two readings draw the same bar: the same windows, and both from this run or both from before it. The time read is
    /// otherwise left out, since it alone changes nothing on the bar.
    /// </summary>
    private bool SameBar(LimitReading? a, LimitReading? b) =>
        a?.Short == b?.Short && a?.Long == b?.Long && a?.PayAsYouGo?.Note == b?.PayAsYouGo?.Note
        && UsageLimits.SamePools(a?.Pools, b?.Pools) && (a?.ReadAt < _limitsSince) == (b?.ReadAt < _limitsSince);

    private FileSystemWatcher? _codexWatcher;
    private string? _codexWatchedFolder;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _codexWatchDebounce;
    private bool _codexReading;
    /// <summary>How long after Codex's last write to a rollout the log is read: a response streams in many writes, and one read at the end of a burst is enough.</summary>
    private static readonly TimeSpan CodexWriteSettle = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Watches the folder Codex writes the day's rollouts to, while a pane that draws on the ChatGPT plan runs, so a plan reading
    /// or a token count it appends reaches the bar and the pane's context meter within a second rather than at the timer's
    /// next tick: no polling, one tail read per burst of writes. The day's folder appears with the day's first session and
    /// changes at midnight, so each timer tick looks again (<see cref="RefreshLimitsAsync"/>); the watcher is re-pointed when
    /// the folder differs, and disposed while no such pane runs, since a Codex run outside SicTerm would otherwise read for a bar that shows no ChatGPT group.
    /// </summary>
    private void WatchCodexRollouts()
    {
        if (_closing) return;
        // None in a distribution that Codex's home was set to by its network path: a look there would start it.
        var folder = ChatGptWanted() && LocalAgentOf("codex") is { } codex ? UsageLimits.CodexFolderToWatch(codex.HistoryDirectory, DateTime.Now) : null;
        if (_codexWatcher is not null && string.Equals(folder, _codexWatchedFolder, StringComparison.OrdinalIgnoreCase)) return;
        _codexWatcher?.Dispose(); _codexWatcher = null; _codexWatchedFolder = null;
        if (folder is null) return;
        try
        {
            _codexWatcher = new FileSystemWatcher(folder, "rollout-*.jsonl") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            void Changed(object? sender, FileSystemEventArgs args) => DispatcherQueue.TryEnqueue(RefreshCodexAfterWrites);
            _codexWatcher.Changed += Changed; _codexWatcher.Created += Changed; _codexWatcher.Renamed += (sender, args) => Changed(sender, args);
            _codexWatcher.EnableRaisingEvents = true;
            _codexWatchedFolder = folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _codexWatcher?.Dispose(); _codexWatcher = null;
            Diagnostics.Log("usage limits: Codex's rollout folder cannot be watched: " + exception.Message);
        }
    }

    /// <summary>One Codex reading once its writes have settled; a write during the wait starts it over.</summary>
    private void RefreshCodexAfterWrites()
    {
        if (_closing) return;
        if (_codexWatchDebounce is null)
        {
            _codexWatchDebounce = DispatcherQueue.CreateTimer();
            _codexWatchDebounce.Interval = CodexWriteSettle;
            _codexWatchDebounce.IsRepeating = false;
            _codexWatchDebounce.Tick += async (_, _) => await RefreshCodexAsync();
        }
        _codexWatchDebounce.Stop();
        _codexWatchDebounce.Start();
    }

    /// <summary>
    /// Codex wrote to a rollout: the ChatGPT plan's windows from the Codex logs alone, kept and drawn when they changed, then the
    /// Codex panes' model and context from the same logs. The other plans and panes keep to the timer.
    /// </summary>
    private async Task RefreshCodexAsync()
    {
        if (_closing || _codexReading || !_preferences.ShowUsageLimits || !ChatGptWanted() || LocalAgentOf("codex") is not { } codexAgent) return;
        _codexReading = true;
        try
        {
            var sessions = CodexSessionKeys(codexAgent);
            var data = _options.DataDirectory;
            var (started, known) = (_chatGptAccount.Generation, _chatGptAccount.Current);
            var (reading, account) = await Task.Run(() =>
            {
                // The account as the auth file says now, at the time it is read; kept only once published.
                var login = CodexAccount.Observe(known, data, codexAgent.HistoryDirectory, DateTimeOffset.UtcNow);
                var codex = CodexPlanReading(codexAgent, sessions);
                // A reading taken before Codex was logged in to another account is that account's.
                return (login is null ? codex : login.Owned(codex), login);
            });
            if (!_closing)
            {
                if (reading is not null) _chatGptSeen = true;
                if (PublishChatGpt(started, account, reading)) RenderLimits();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Diagnostics.Log("usage limits: a Codex reading could not be read: " + exception.Message);
        }
        finally { _codexReading = false; }
        // The Codex panes' model and context come from the same logs; a write with no plan reading still moves them.
        if (!_closing) await RefreshContextAsync(tool: "codex");
    }

    /// <summary>
    /// The sessions of the running Codex panes that share <paramref name="codexAgent"/>'s home, as the catalog keys them: a pane of an agent
    /// with a home of its own may be logged in to another account, whose logs say nothing of this one's plan.
    /// </summary>
    private string[] CodexSessionKeys(Sic.Core.Agents.AgentDefinition codexAgent) => AllPanes.Where(pane => pane.IsRunning && pane.Descriptor is { SessionId: not null, Host: null }
            && AgentInPane(pane.Descriptor) is { } runs && Sic.Core.Agents.LocalAgents.ShareHome(codexAgent, runs))
        .Select(pane => TabLabels.Key(pane.Descriptor.AgentId, pane.Descriptor.SessionId!)).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// The latest plan windows in the running Codex panes' logs and the newest logs of the last two days, or null: dated records
    /// alone (<see cref="UsageLimits.FromCodexRollouts"/>), so an undated one never passes for fresh. Off the UI thread.
    /// </summary>
    private LimitReading? CodexPlanReading(Sic.Core.Agents.AgentDefinition codexAgent, IEnumerable<string> sessionKeys) =>
        // A session the catalog has from another home (one copied from this) has its log there, which may be another account's.
        UsageLimits.FromCodexRollouts(sessionKeys.Select(key => _catalog.GetHeader(key)).OfType<Sic.Core.Sessions.Conversation>()
            .Where(found => Sic.Core.Agents.LocalAgents.ShareHome(codexAgent, codexAgent with { HistoryDirectory = found.HistoryDirectory })).Select(found => found.SourcePath)
            .Concat(UsageLimits.RecentCodexRollouts(codexAgent.HistoryDirectory, DateTime.Now)).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Sets aside the kept ChatGPT reading when it was taken before Codex's present login (<see cref="CodexAccount"/>): another
    /// account's windows say nothing of the plan in use, so the bar shows none and ls notes no quota until the plan is read again.
    /// True when it did.
    /// </summary>
    private bool DropChatGptBefore(PlanAccount? account)
    {
        if (account is null || _limitReadings.GetValueOrDefault(ChatGptPlanId) is not { } kept || account.Owned(kept) is not null) return false;
        _limitReadings.Remove(ChatGptPlanId);
        Diagnostics.Log("usage limits: Codex is logged in to another account; the ChatGPT reading taken before is set aside");
        return true;
    }

    /// <summary>The ChatGPT account the refreshes publish under (<see cref="PlanAccountGate"/>).</summary>
    private readonly PlanAccountGate _chatGptAccount = new();

    /// <summary>The account the held ChatGPT reading was kept under (<see cref="HeldAccountReading"/>).</summary>
    private readonly HeldAccountReading _chatGptHeld = new();

    /// <summary>
    /// Publishes one refresh's ChatGPT reading, observed under <paramref name="account"/> by a refresh that began at generation
    /// <paramref name="started"/>. Refused, with nothing kept or written, when another refresh has since published another account,
    /// so a slow refresh never brings back the earlier account's reading. Otherwise a reading of an earlier account is set aside,
    /// the reading is kept when newer, and the account and the reading are written to the data folder, in that order alone
    /// (<see cref="PersistChatGptAsync"/>). True when the bar changed.
    /// </summary>
    private bool PublishChatGpt(int started, PlanAccount? account, LimitReading? reading)
    {
        if (!_chatGptAccount.TryPublish(started, account))
        {
            Diagnostics.Log("usage limits: a ChatGPT reading begun before Codex's account changed is not kept");
            return false;
        }
        var before = _limitReadings.GetValueOrDefault(ChatGptPlanId);
        var current = _chatGptAccount.Current;
        DropChatGptBefore(current);
        // Another account's held reading goes whatever its date, so a clock ahead never lets it back on a later refresh.
        if (_limitReadings.ContainsKey(ChatGptPlanId) && !_chatGptHeld.Stands(current))
        {
            _limitReadings.Remove(ChatGptPlanId);
            Diagnostics.Log("usage limits: the ChatGPT reading held was another account's; set aside");
        }
        // Counted and named as the account's, so the file kept and the reading held say whose they are.
        if (current is not null) reading = current.Own(reading);
        if (reading is not null)
        {
            _limitReadings[ChatGptPlanId] = UsageLimits.Latest(_limitReadings.GetValueOrDefault(ChatGptPlanId), reading)!;
            _chatGptHeld.Kept(current);
        }
        if (current is not null || reading is not null) _ = PersistChatGptAsync(current, reading);
        return !SameBar(before, _limitReadings.GetValueOrDefault(ChatGptPlanId));
    }

    private ChatGptStore? _chatGptStore;

    /// <summary>
    /// Keeps the published account and ChatGPT reading in the data folder through the one writer (<see cref="ChatGptStore"/>), so
    /// the plan counts as seen across restarts and <c>sic limits</c> shows it; steps that finish out of order still leave the newest.
    /// </summary>
    private async Task PersistChatGptAsync(PlanAccount? account, LimitReading? reading)
    {
        _chatGptStore ??= new ChatGptStore(_options.DataDirectory);
        try
        {
            if (!await _chatGptStore.KeepAsync(account, reading)) Diagnostics.Log("usage limits: the ChatGPT reading or its account could not be kept");
        }
        catch (Exception exception) { Diagnostics.Log("usage limits: the ChatGPT reading could not be kept: " + exception.GetType().Name + ": " + exception.Message); }
    }

    /// <summary>When each plan was last read again for <see cref="FreshenSpentPlanAsync"/>.</summary>
    private readonly Dictionary<string, DateTimeOffset> _spentPlanRead = new(StringComparer.Ordinal);
    /// <summary>How long a plan read again for ls or spawn is not read again: one ls lists every profile of the plan.</summary>
    private static readonly TimeSpan SpentPlanReread = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The plan of <paramref name="tool"/>, whose kept reading shows a pool spent, read again in the background after ls or spawn
    /// gave its note from what was known, since the timer reads a plan only while a pane that draws on it runs: off the window's
    /// thread, the plan's reading in the data folder, and for the ChatGPT plan the newest Codex logs, replace the kept one when
    /// newer (a fresher reading below the limit clears the note for the next ls), and a ChatGPT reading from before Codex's
    /// present login is set aside (<see cref="DropChatGptBefore"/>). Once per <see cref="SpentPlanReread"/> per plan. Never throws:
    /// a read that fails leaves the kept reading, and the note, as they were.
    /// </summary>
    internal async Task FreshenSpentPlanAsync(string tool)
    {
        var now = DateTimeOffset.UtcNow;
        if (_closing || Sic.Core.Teams.QuotaSignals.HintPlan(tool) is not { } plan || now - _spentPlanRead.GetValueOrDefault(plan, DateTimeOffset.MinValue) < SpentPlanReread) return;
        _spentPlanRead[plan] = now;
        try
        {
            var data = _options.DataDirectory;
            var codexAgent = plan == ChatGptPlanId ? LocalAgentOf("codex") : null;
            var sessions = codexAgent is not null ? CodexSessionKeys(codexAgent) : [];
            var (started, known) = (_chatGptAccount.Generation, _chatGptAccount.Current);
            var (fresher, account) = await Task.Run(() =>
            {
                if (plan != ChatGptPlanId) return (plan == GeminiPlan ? AgyStatusLine.Read(data) : ClaudeStatusLine.Read(data), (PlanAccount?)null);
                var login = codexAgent is null ? null : CodexAccount.Observe(known, data, codexAgent.HistoryDirectory, DateTimeOffset.UtcNow);
                // Each reading counted from Codex's present login before the newer is taken, as the timer does: a foreign reading on
                // disk dated later never hides a valid one of the present account.
                LimitReading? Counted(LimitReading? reading) => login is null ? reading : login.Owned(reading);
                var reading = UsageLimits.Latest(Counted(ChatGptPlan.Read(data)), codexAgent is null ? null : Counted(CodexPlanReading(codexAgent, sessions)));
                return (reading, login);
            });
            if (_closing) return;
            if (plan == ChatGptPlanId)
            {
                if (PublishChatGpt(started, account, fresher)) RenderLimits();
                return;
            }
            var before = _limitReadings.GetValueOrDefault(plan);
            if (fresher is not null) _limitReadings[plan] = UsageLimits.Latest(_limitReadings.GetValueOrDefault(plan), fresher)!;
            if (!SameBar(before, _limitReadings.GetValueOrDefault(plan))) RenderLimits();
        }
        catch (Exception exception)
        {
            Diagnostics.Log("usage limits: a reading could not be read again for a quota note: " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    private FileSystemWatcher? _contextWatcher;
    private bool _contextPruned;
    /// <summary>How long a session's kept context reading outlives its last update; the files are cleared of older ones once per run.</summary>
    private static readonly TimeSpan ContextReadingsKept = TimeSpan.FromDays(30);

    /// <summary>
    /// The status line writes each Claude Code session's context window to a file of its own (<see cref="ClaudeStatusLine.ContextFile"/>)
    /// after each reply; the watcher brings it to that session's pane at once (docs/decisions/context-window.md).
    /// </summary>
    private void WatchContextReadings()
    {
        if (_contextWatcher is not null || _closing) return;
        try
        {
            var folder = ClaudeStatusLine.ContextFolder(_options.DataDirectory);
            Directory.CreateDirectory(folder);
            _contextWatcher = new FileSystemWatcher(folder, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            void Changed(object? sender, FileSystemEventArgs args)
            {
                // The helper writes a temporary file and moves it into place; only the file named for a session is a reading.
                if (ClaudeStatusLine.ContextSessionOf(args.FullPath) is { } session) DispatcherQueue.TryEnqueue(async () => await ContextWrittenAsync(session));
            }
            _contextWatcher.Changed += Changed; _contextWatcher.Created += Changed; _contextWatcher.Renamed += (sender, args) => Changed(sender, args);
            _contextWatcher.EnableRaisingEvents = true;
            // Once per run, though the watcher is made again each time a pane that draws on a plan starts after none ran.
            if (!_contextPruned) { _contextPruned = true; _ = Task.Run(() => { ClaudeStatusLine.PruneContext(_options.DataDirectory, ContextReadingsKept, DateTimeOffset.UtcNow); _bridges.Readings.Prune(ContextReadingsKept); }); }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Diagnostics.Log("usage limits: the context folder cannot be watched: " + exception.Message);
        }
    }

    /// <summary>
    /// A Claude Code session's reading was written. When it came from a running Claude Code pane's own process (the pane's ID
    /// and the process are in it, <see cref="PaneOrigin"/>) and names another session than the pane's, that process has moved on,
    /// with /clear or an in-pane /resume, and the pane follows it (<see cref="FollowSession"/>); a reading of the pane's own
    /// session tells the pane which process is its own. Then the session's pane shows the reading.
    /// </summary>
    private async Task ContextWrittenAsync(string session)
    {
        if (_closing) return;
        var data = _options.DataDirectory;
        // Whose reading it is, is known only once it is read: a pane started again meanwhile does not learn the process it had before from it.
        var runs = AllPanes.Select(pane => pane.CurrentRunKey).ToHashSet();
        var reading = await Task.Run(() => ClaudeStatusLine.ReadContext(data, session));
        if (_closing) return;
        // This PC's panes alone: a distribution's are told of by its own status line (TakeHostReading), and its processes are not this PC's.
        // A lead started with the status line learns its process whether or not the meter shows now (joining its sub-agents again needs it).
        if ((_preferences.ShowUsageLimits || (reading?.Pane is { } leadPane && _paneTeams.GetValueOrDefault(leadPane) is { LeadId: null, StatusLineAtLaunch: true }))
            && reading is { Pane: { } paneId, AgentProcess: { } process }
            && AllPanes.FirstOrDefault(pane => pane.Descriptor.Id == paneId && pane.Descriptor.Host is null && ToolOfAgent(pane.Descriptor.AgentId) is "claude" or "agy" && pane.IsRunning && runs.Contains(pane.CurrentRunKey)) is { } pane)
        {
            if (string.Equals(pane.Descriptor.SessionId, reading.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                if (pane.AgentProcess is null || pane.AgentProcess == process) pane.Proof.Proved(reading.SessionId, reading.ReadAt);
                // A lead takes only a reading of this launch, newer than the last, and looks for a wake at once (its evidence came).
                if (_paneTeams.GetValueOrDefault(paneId) is { LeadId: null } lead) { LearnLeadProcess(pane, lead, reading); QueueWakeScan(paneId); if (UnjoinedPanes(paneId).Count > 0) QueueJoins(); }
                else pane.AgentProcess ??= process;
            }
            // A new Antigravity pane learns its conversation here, from agy's first report of one (BindCreatedAgyAsync is the fallback).
            else if (pane.Descriptor.SessionId is null && _preferences.Agents.FirstOrDefault(agent => agent.Id == pane.Descriptor.AgentId) is { ToolId: "agy" } agy)
            {
                pane.AgentProcess = process;
                pane.Proof.Proved(reading.SessionId, reading.ReadAt);
                LinkCreated(pane, agy, reading.SessionId);
                _ = RefreshHistoryAsync();
            }
            else if (_paneTeams.GetValueOrDefault(paneId) is { LeadId: null, Tool: "claude" })
            {
                // Which process is the lead's is told by its own session's reading alone, which may be there before it is looked at here.
                var stamp = pane.CurrentStamp;
                var own = pane.AgentProcess is null && pane.Descriptor.SessionId is { } bound ? await Task.Run(() => ClaudeStatusLine.ReadContext(data, bound)) : null;
                if (_closing) return;
                // Linked to another conversation meanwhile: its own reading is that one's, and all of it is looked at again.
                if (pane.IsCurrentRun(stamp.Run) && !pane.IsCurrentStamp(stamp)) { await ContextWrittenAsync(session); return; }
                if (pane.IsRunning && pane.IsCurrentRun(stamp.Run) && _paneTeams.GetValueOrDefault(paneId) is { LeadId: null, Tool: "claude" } lead)
                {
                    (pane.AgentProcess, lead.ProcessReadAt, var moves) = PaneOrigin.LeadMoves(paneId, pane.Descriptor.SessionId, pane.AgentProcess, reading, own, lead.LaunchedAt, lead.ProcessReadAt);
                    if (moves) { pane.Proof.Proved(reading.SessionId, reading.ReadAt); FollowSession(pane, reading.SessionId); }
                }
            }
            else if (_paneTeams.GetValueOrDefault(paneId) is var team
                && PaneOrigin.Moves(pane.Descriptor.SessionId, pane.AgentProcess, reading, team?.LaunchedAt ?? pane.CurrentStart?.At, team?.ProcessReadAt))
            {
                if (team is not null) team.ProcessReadAt = reading.ReadAt;
                pane.AgentProcess = process;
                pane.Proof.Proved(reading.SessionId, reading.ReadAt);
                FollowSession(pane, reading.SessionId);
            }
        }
        await RefreshContextAsync(session);
    }

    /// <summary>
    /// Moves a running Claude Code pane to the session its process went on to (<see cref="ContextWrittenAsync"/>): the pane
    /// resumes, links and is found under that session from here on, and the session it left is a closed conversation like any
    /// other. The name and color the pane wore are copied to the new conversation unless it has its own (November 11, 2026, with
    /// Chris), with the pane's folder; it is unsaved until the catalog holds its transcript (<see cref="NoteSavedSessionsAsync"/>).
    /// </summary>
    private void FollowSession(SessionPane pane, string sessionId)
    {
        if (HostOf(pane) is not { } host) return;
        var was = pane.Descriptor;
        var key = TabLabels.Key(was.AgentId, sessionId);
        var header = _catalog.GetHeader(key);
        var name = (pane.ConversationKey is { } old ? _preferences.ConversationNames.GetValueOrDefault(old) : null)
            ?? was.CustomTitle ?? (host.Panes.Count == 1 ? host.Saved.CustomTitle : null);
        if (name is not null) _preferences.ConversationNames.TryAdd(key, name);
        if (host.Saved.Color is { } color) _preferences.ConversationColors.TryAdd(key, color);
        if (was.FullFolderKey is { } folder) _preferences.ConversationFolders.TryAdd(key, folder);
        if (_paneTeams.GetValueOrDefault(was.Id) is { } team)
        {
            team.Conversation = team.Conversation.Observe(sessionId);
            // A sub-agent's process went on from the conversation known to be its own. From a guess, this is one still.
            if (team.KnownSession is not null) team.KnownSession = sessionId;
        }
        pane.UpdateIdentity(was with { SessionId = sessionId, Title = header?.Title ?? NewTitle(was.AgentId, was.WorkingDirectory), Unsaved = header is null });
        // Only here: a link that is found, chosen or corrected is of the conversation the agent was in all along.
        if (was.SessionId is not null) _attention.NewConversation(AttentionOf(pane));
        host.Saved = host.Saved with { Panes = host.Panes.Select(item => item.Descriptor).ToList() };
        host.Item.Tag = host.Saved;
        Diagnostics.Log("context window: pane " + was.Id + " followed its " + AgentName(was.AgentId) + " process from " + (was.SessionId ?? "no session") + " to " + sessionId);
        RefreshTabStatus(host);
        PaintTab(host);
        SavePreferences();
        SaveLayout();
        RefreshConversationRows();
    }

    /// <summary>
    /// Reads the model and context window of <paramref name="sessionId"/>'s pane, of the panes that run <paramref name="tool"/>, or of
    /// every agent pane, off the UI thread and shows it in the pane's header: while the pane runs and the setting is on, else
    /// the meter goes. Each agent's reading comes from what it writes (docs/decisions/context-window.md): Claude Code's from
    /// the status line's kept file, Codex's from its rollout, OpenCode's and Grok's from their databases.
    /// </summary>
    internal async Task RefreshContextAsync(string? sessionId = null, string? tool = null, CancellationToken cancellationToken = default)
    {
        if (_closing) return;
        foreach (var pane in AllPanes.Where(pane => ToolOfAgent(pane.Descriptor.AgentId) is var runs && LimitAgents.Contains(runs) && (tool is null || runs == tool)
            && (sessionId is null || string.Equals(pane.Descriptor.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))).ToArray())
        {
            await RefreshPaneContextAsync(pane, cancellationToken);
            if (_closing) return;
        }
    }

    /// <summary>The same of one pane.</summary>
    private async Task RefreshPaneContextAsync(SessionPane pane, CancellationToken cancellationToken = default)
    {
        // Whatever has the context read again may have come with a compaction, which is counted whether or not the context is shown.
        _ = RefreshPaneCompactionsAsync(pane);
        if (!_preferences.ShowUsageLimits || !pane.IsRunning || pane.Descriptor.SessionId is not { } id) { pane.ShowContext(null); return; }
        var stamp = pane.CurrentStamp;
        var number = pane.ContextReads.Begin();
        var paneAgent = pane.Descriptor.AgentId;
        // As the pane runs it, its own home included. None on another host, whose status line's last word is kept here by itself, or
        // whose helper is asked; its paths name nothing here.
        var definition = AgentInPane(pane.Descriptor);
        var data = _options.DataDirectory;
        var paneTool = ToolOfAgent(paneAgent);
        var paneHost = pane.Descriptor.Host;
        // Read in the distribution, whose answer keeps no other pane waiting.
        if (paneHost is not null && HostUsage.ReadsContext(paneTool)) { _ = RefreshHostContextAsync(pane); return; }
        var reading = await Task.Run(() => paneHost is null ? ReadContext(paneAgent, paneTool, id, definition, data) : _bridges.Readings.ReadContext(paneHost, paneTool, id), cancellationToken);
        if (_closing) return;
        // The pane may have exited, been started again, or gone on to another session, while the reading was made; the setting may have been turned
        // off, and a read that began later may be done already.
        if (_preferences.ShowUsageLimits && pane.IsRunning && pane.IsCurrentStamp(stamp)) pane.ShowContextRead(reading, number);
    }

    /// <summary>
    /// A pane was linked to a session, however that came about, or let go of one: its header is read again at once, rather than at the timer's next
    /// tick. A new Codex session's log may have come with a new day's folder, which is watched from then on.
    /// </summary>
    private void ReadContextOfSession(SessionPane pane)
    {
        if (_closing || ToolOfAgent(pane.Descriptor.AgentId) is not { } tool || !LimitAgents.Contains(tool)) return;
        // Once whoever changed the session is done with the pane.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing || PaneById(pane.Descriptor.Id) != pane) return;
            if (tool == "codex" && pane.Descriptor.Host is null && _limitsWatcher is not null) WatchCodexRollouts();
            _ = RefreshPaneContextAsync(pane);
        });
    }

    /// <summary>One session's reading from its agent's own files; null when the agent has written nothing for it yet.</summary>
    private ContextReading? ReadContext(string agentId, string tool, string sessionId, Sic.Core.Agents.AgentDefinition? definition, string data)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            switch (tool)
            {
                case "claude": return ClaudeStatusLine.ReadContext(data, sessionId);
                // The status line's reading, which has the share; else the transcript's model and tokens.
                case "agy": return ClaudeStatusLine.ReadContext(data, sessionId)
                    ?? (definition is null ? null : AgyContext.Read(sessionId, Sic.Core.Sessions.AgyHistoryReader.TranscriptPath(definition, sessionId), now));
                case "codex":
                    // The rollout the catalog recorded for the session, or, for a new one that is not in the catalog yet, its own among the newest.
                    return definition is null ? null : CodexContext.ReadPane(definition, sessionId, _catalog.GetHeader(Sic.Core.Appearance.TabLabels.Key(agentId, sessionId)), now);
                case "opencode": return definition is null ? null : OpenCodeContext.Read(definition, sessionId, now);
                case "grok": return definition is null ? null : GrokContext.Read(sessionId, definition.HistoryDirectory, now);
                default: return null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            Diagnostics.Log("context window: " + agentId + " " + sessionId + ": " + exception.Message);
            return null;
        }
    }

    /// <summary>
    /// Reads off the UI thread what decides the groups and their numbers, keeps each plan's latest reading, and redraws: the
    /// Claude plan's kept reading while a Claude Code pane runs; and while a pane that draws on the ChatGPT plan, or may, runs (Codex, OpenCode),
    /// OpenCode's sessions' providers, the plan's kept reading, the running Codex panes' logs and the newest logs of the last
    /// two days. A pane of one plan alone reads
    /// nothing of the other's: a Claude Code session used to read the Codex logs every 20 seconds for a group not shown.
    /// With <paramref name="context"/>, the panes' models and context windows are read again afterwards, as the timer has them.
    /// </summary>
    internal async Task RefreshLimitsAsync(bool context = true)
    {
        RefreshHostPlans();
        if (_limitsReading || _closing) return;
        _limitsReading = true;
        // The day's rollout folder may have appeared, or the day changed, since the watcher was pointed.
        if (_limitsWatcher is not null) WatchCodexRollouts();
        try
        {
            var panes = AllPanes.Where(pane => pane.IsRunning).Select(pane => (Tool: LocalToolOf(pane.Descriptor), Agent: AgentInPane(pane.Descriptor), pane.Descriptor.SessionId)).ToList();
            if (_preferences.ShowUsageLimits && panes.Any(pane => LimitAgents.Contains(pane.Tool)))
            {
                var data = _options.DataDirectory;
                // This PC's agent for each tool, by the tool: what a plan, one for the PC, is read through (LocalAgentOf: one that runs). A pane's
                // own session is read through the agent as the pane runs it (AgentInPane), whose home it is in.
                var agents = LimitAgents.Select(tool => (tool, Agent: LocalAgentOf(tool))).Where(item => item.Agent is not null).ToDictionary(item => item.tool, item => item.Agent!, StringComparer.Ordinal);
                static string SessionKey(Sic.Core.Agents.AgentDefinition agent, string sessionId) => Sic.Core.Agents.LocalAgents.SessionKey(agent, sessionId);
                var openCodeSessions = panes.Where(pane => pane is { Tool: "opencode", Agent: not null, SessionId: not null }).Select(pane => (Agent: pane.Agent!, SessionId: pane.SessionId!))
                    .DistinctBy(pane => SessionKey(pane.Agent, pane.SessionId)).ToList();
                var codexSessions = agents.GetValueOrDefault("codex") is { } codexDefined ? CodexSessionKeys(codexDefined) : [];
                bool Runs(string tool) => panes.Any(pane => pane.Tool == tool);
                var now = DateTimeOffset.UtcNow;
                if (Runs("grok") && agents.GetValueOrDefault("grok") is { IsOn: true } grok) _ = RefreshGrokUsageAsync(grok, now);
                var known = new Dictionary<string, string?>(_openCodeProviders, StringComparer.Ordinal);
                bool ChatGptMayBeInUse(Dictionary<string, string?> providers) => ChatGptPlan.MayBeInUse(panes.Select(pane => (pane.Tool, ProviderIn(providers, pane.Agent, pane.SessionId))));
                var seenBefore = _chatGptSeen;
                var (started, knownAccount) = (_chatGptAccount.Generation, _chatGptAccount.Current);
                var result = await Task.Run(() =>
                {
                    // The Claude plan: the status line's file.
                    var claude = Runs("claude") ? ClaudeStatusLine.Read(data) : null;
                    var gemini = Runs("agy") ? AgyStatusLine.Read(data) : null;
                    // No pane draws on the ChatGPT plan: nothing of it is read, and what was known of it stays.
                    if (!ChatGptMayBeInUse(known)) return (claude, gemini, providers: new Dictionary<string, string?>(StringComparer.Ordinal), chatGpt: (LimitReading?)null, seen: seenBefore, account: (PlanAccount?)null);
                    var providers = new Dictionary<string, string?>(StringComparer.Ordinal);
                    // A provider once known stays; one not yet written (before the session's first message) is looked for again.
                    foreach (var (openCode, id) in openCodeSessions)
                        providers[SessionKey(openCode, id)] = known.GetValueOrDefault(SessionKey(openCode, id)) ?? Sic.Core.Sessions.OpenCodeHistoryReader.Provider(openCode, id);
                    // Now that they are known, all may be on other providers.
                    if (!ChatGptMayBeInUse(providers)) return (claude, gemini, providers, chatGpt: (LimitReading?)null, seen: seenBefore, account: (PlanAccount?)null);
                    var codexAgent = agents.GetValueOrDefault("codex");
                    // The readings count from Codex's present login, observed as the auth file is read: one taken before it moved
                    // to another account is that account's. Kept and written only once published (PublishChatGpt).
                    var account = codexAgent is null ? null : CodexAccount.Observe(knownAccount, data, codexAgent.HistoryDirectory, DateTimeOffset.UtcNow);
                    LimitReading? Counted(LimitReading? reading) => account is null ? reading : account.Owned(reading);
                    var stored = ChatGptPlan.Read(data);
                    var kept = Counted(stored);
                    var codex = codexAgent is not null ? Counted(CodexPlanReading(codexAgent, codexSessions)) : null;
                    var chatGpt = UsageLimits.Latest(kept, codex);
                    // Seen is whether the plan was ever read on this PC, whichever account it was.
                    return (claude, gemini, providers, chatGpt, seen: stored is not null || chatGpt is not null, account);
                });
                if (result.claude is not null) _limitReadings[ClaudePlan] = UsageLimits.Latest(_limitReadings.GetValueOrDefault(ClaudePlan), result.claude)!;
                if (result.gemini is not null)
                {
                    _limitReadings[GeminiPlan] = UsageLimits.Latest(_limitReadings.GetValueOrDefault(GeminiPlan), result.gemini)!;
                    _ = ReadAgyGroupsWhenWantedAsync(_limitReadings[GeminiPlan]);
                }
                if (result.account is not null || result.chatGpt is not null) PublishChatGpt(started, result.account, result.chatGpt);
                _chatGptSeen = result.seen;
                foreach (var (id, provider) in result.providers) _openCodeProviders[id] = provider;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            Diagnostics.Log("usage limits: a reading could not be read: " + exception.Message);
        }
        finally { _limitsReading = false; }
        if (_closing) return;
        RenderLimits();
        // The agents that write their usage to their own logs and databases are read again with the plans, on the same timer.
        if (context) await RefreshContextAsync();
    }

    /// <summary>Redraws the groups from the kept readings at the present time; cheap, so it runs with each refresh.</summary>
    private void RenderLimits(IReadOnlyList<(string Plan, IReadOnlyList<string> Agents)>? plans = null)
    {
        _limitsPanel.Children.Clear();
        var now = DateTimeOffset.Now;
        foreach (var (plan, agents) in plans ?? LimitPlansShown())
        {
            var divider = new Border { Width = 1, Height = 14, Background = _theme.LimitDivider, VerticalAlignment = VerticalAlignment.Center };
            _limitsPanel.Children.Add(divider);
            _limitsPanel.Children.Add(LimitGroup(plan, agents, ShownReading(plan), now));
        }
    }

    /// <summary>
    /// One plan's group: the marks of the agents drawing on it (the tabs' own tiles, smaller), the plan's name, and a meter per
    /// window, or a dash before any reading.
    /// </summary>
    private StackPanel LimitGroup(string id, IReadOnlyList<string> agents, LimitReading? reading, DateTimeOffset now)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Tag = id, Background = _theme.Transparent };
        var marks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        foreach (var agent in agents) marks.Children.Add(_theme.AgentTile(agent, 14));
        group.Children.Add(marks);
        var (host, plan) = PlanOf(id);
        var name = BarText(LimitNames[plan]);
        name.FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 };
        name.Visibility = _statusCompact ? Visibility.Collapsed : Visibility.Visible;
        group.Children.Add(name);
        // Which login it is stays in a narrow bar too, where the plan's name goes.
        if (HostBadge(HostLabels.Badge(host), _theme.BarInk, _theme.LimitDivider) is { } badge) group.Children.Add(badge);
        var windows = reading?.Windows.ToList() ?? [];
        if (windows.Count == 0)
        {
            var dash = BarText("—"); dash.Opacity = _theme.Faded(0.72);
            group.Children.Add(dash);
        }
        // A reading kept from before this run may be another account's, or the plan may have moved or been reset since.
        var earlier = reading is not null && reading.ReadAt < _limitsSince;
        var continues = reading?.PayAsYouGo?.ContinuesPastLimit == true;
        foreach (var window in windows) group.Children.Add(LimitWindowView(window, now, earlier, continuesPastLimit: continues));
        if (!_statusCompact && continues && UsageLimits.State(reading?.Long, now) is LimitState.Near or LimitState.Reached)
            group.Children.Add(BarText("after 100%: pay as you go"));
        // More pools than the bar shows: a mark says so, and the flyout lists them all.
        if (reading?.Pools is { Count: > 1 })
        {
            var more = BarText("\u25BE"); more.Opacity = _theme.Faded(0.72); more.Margin = new Thickness(-2, 0, 0, 0);
            group.Children.Add(more);
        }
        // Click-only: a tooltip would cover the flyout the click opens, which says everything one did.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(group, LimitName(id) + " usage limits");
        group.Tapped += (_, args) => { args.Handled = true; ShowLimitFlyout(group, id); };
        return group;
    }

    /// <summary>
    /// The flyout a plan's group opens: each pool the plan reports, the one in use first, with its windows as the bar draws
    /// them and when each resets, then when the reading was made. A plan of one pool lists its own windows.
    /// </summary>
    internal Flyout ShowLimitFlyout(FrameworkElement anchor, string plan)
    {
        var reading = ShownReading(plan);
        var now = DateTimeOffset.Now;
        var earlier = reading is not null && reading.ReadAt < _limitsSince;
        var stack = new StackPanel { Spacing = 10, MinWidth = 220 };
        stack.Children.Add(_theme.Eyebrow(LimitName(plan) + " usage limits"));
        var rows = reading is null ? new List<(string Name, string? Models, List<LimitWindow> Windows)>() : LimitRows(reading, LimitNames[PlanOf(plan).Plan]);
        if (rows.Count == 0) stack.Children.Add(_theme.Tertiary("No reading yet"));
        foreach (var (name, models, windows) in rows)
        {
            var row = new StackPanel { Spacing = 4 };
            var title = BarText(name, _theme.Text);
            title.FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 };
            row.Children.Add(title);
            // The models that draw on the pool, when the agent lists them: small, wrapped to the flyout's width.
            if (models is not null)
            {
                var list = _theme.Tertiary(models);
                list.TextTrimming = TextTrimming.None; list.TextWrapping = TextWrapping.Wrap; list.MaxWidth = 300;
                row.Children.Add(list);
            }
            foreach (var window in windows)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                line.Children.Add(LimitWindowView(window, now, earlier, _theme.Text, reading?.PayAsYouGo?.ContinuesPastLimit == true));
                line.Children.Add(_theme.Tertiary((window.ResetsAt <= now ? "Reset " : "Resets ") + When(window.ResetsAt, now)));
                row.Children.Add(line);
            }
            stack.Children.Add(row);
        }
        if (reading?.PayAsYouGo is { ContinuesPastLimit: true } billing) stack.Children.Add(_theme.Tertiary("After 100%: " + billing.Note));
        if (reading is not null) stack.Children.Add(_theme.Tertiary("Read " + When(reading.ReadAt, now) + (earlier ? ", before SicTerm started" : "")));
        var flyout = new Flyout { Content = stack, Placement = FlyoutPlacementMode.Top };
        flyout.ShowAt(anchor);
        return flyout;
    }

    /// <summary>The flyout's rows: each pool by its name with its models and windows, or the plan's own windows under its name when it reports one pool.</summary>
    internal static List<(string Name, string? Models, List<LimitWindow> Windows)> LimitRows(LimitReading reading, string planName) =>
        reading.Pools is { Count: > 0 } pools
            ? pools.Select(pool => (pool.DisplayName, pool.Models, Windows: pool.Windows.ToList())).Where(row => row.Windows.Count > 0).ToList()
            : reading.Windows.Any() ? [(planName, null, reading.Windows.ToList())] : [];

    /// <summary>One window's label, meter and number; <paramref name="earlier"/>, a reading from before this run, is drawn grey and dimmed, never bold.</summary>
    private StackPanel LimitWindowView(LimitWindow window, DateTimeOffset now, bool earlier = false, Brush? ink = null, bool continuesPastLimit = false)
    {
        var state = UsageLimits.State(window, now);
        var view = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        if (window.Label.Length > 0)
        {
            var label = BarText(window.Label, ink); label.Opacity = _theme.Faded(0.72);
            view.Children.Add(label);
        }
        var meter = new Grid { Width = MeterWidth, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        meter.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = _theme.LimitTrack, VerticalAlignment = VerticalAlignment.Center });
        var used = state == LimitState.Unknown ? 0 : Math.Clamp(window.UsedPercent, 0, 100);
        if (used > 0)
            meter.Children.Add(new Border
            {
                Width = Math.Max(2, MeterWidth * used / 100), Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center, Background = earlier ? _theme.LimitUnknown : LimitBrush(state)
            });
        // The tick: how much of the window's time has passed. Fill past it means the limit is being used faster than time passes.
        if (state != LimitState.Unknown && window.Length > TimeSpan.Zero)
            meter.Children.Add(new Border
            {
                Width = 1, Height = 8, HorizontalAlignment = HorizontalAlignment.Left, Background = ink ?? _theme.BarInk,
                Margin = new Thickness(Math.Clamp(MeterWidth * window.ElapsedPercent(now) / 100 - 0.5, 0, MeterWidth - 1), 0, 0, 0)
            });
        view.Children.Add(meter);
        var number = BarText(state switch
        {
            LimitState.Unknown => "—",
            LimitState.Reached when !continuesPastLimit => window.ResetsAt.ToLocalTime().ToString("t"),
            _ => window.PercentText
        }, ink);
        number.MinWidth = 26; number.TextAlignment = TextAlignment.Right;
        if (earlier) number.Opacity = _theme.Faded(0.72);
        else if (state is LimitState.Near or LimitState.Reached) number.FontWeight = new Windows.UI.Text.FontWeight { Weight = 700 };
        view.Children.Add(number);
        return view;
    }

    private Brush LimitBrush(LimitState state) => state switch
    {
        LimitState.OnPace => _theme.LimitOnPace,
        LimitState.Ahead => _theme.LimitAhead,
        LimitState.Near or LimitState.Reached => _theme.LimitNear,
        _ => _theme.LimitUnknown
    };

    private TextBlock BarText(string text, Brush? ink = null) => new TextBlock
    {
        Text = text, FontFamily = Theme.Body, Foreground = ink ?? _theme.BarInk, VerticalAlignment = VerticalAlignment.Center
    }.Sized(12);

    /// <summary>A time today as @ 6:01pm, another day with its weekday: Sun @ 7:02am.</summary>
    private static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        // A twelve-hour clock reads 6:01pm, as compact as the bar it explains; a twenty-four-hour one is the culture's own.
        var clock = culture.DateTimeFormat.ShortTimePattern.Contains('t')
            ? local.ToString("h:mm", culture) + local.ToString("tt", culture).ToLowerInvariant() : local.ToString("t", culture);
        return (local.Date == now.ToLocalTime().Date ? "@ " : local.ToString("ddd", culture) + " @ ") + clock;
    }

    /// <summary>Drops the agents' names and the history line from a narrow status bar, so the meters and numbers keep their room.</summary>
    private void FitStatusBar(double width)
    {
        var compact = width < CompactStatusWidth * TextSizes.Scale * TextSizes.WindowsScale;
        if (compact == _statusCompact) return;
        _statusCompact = compact;
        _statusDetail.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (_commsToggleLabel is not null) _commsToggleLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RenderLimits();
        // The status line's last words are for a wide bar alone.
        if (_welcome is not null) UpdateStatus();
    }

    /// <summary>
    /// The settings that make SicTerm the agent's status line for a pane it starts, for the tools it reads one from (by ToolId),
    /// Claude Code and Antigravity: the user's own status line's fields, with SicTermStatusLine.exe as its command. None when
    /// the setting is off, for another agent, when the agent's own arguments already give settings, or when the helper is missing.
    /// </summary>
    private string? LimitSettings(Sic.Core.Agents.AgentDefinition agent, string directory)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, ClaudeStatusLine.ExecutableName);
        if (ClaudeStatusLine.StatusLineTool(agent) is not { } tool || !_preferences.ShowUsageLimits || !File.Exists(executable)) return null;
        var data = _options.Isolated ? _options.DataDirectory : null;
        return tool == "agy" ? AgyStatusLine.SettingsJson(AgyStatusLine.Command(executable, data, ShortPath), AgyStatusLine.UserStatusLine(agent.HistoryDirectory))
            : ClaudeStatusLine.SettingsJson(ClaudeStatusLine.Command(executable, data, ShortPath), ClaudeStatusLine.UserStatusLine(agent.HistoryDirectory, directory));
    }

    /// <summary><c>--settings</c> and a file in the data folder with <paramref name="json"/>, which the agent applies to that session alone; null when there is none or the file cannot be written.</summary>
    private string[]? SettingsArguments(Sic.Core.Agents.AgentDefinition agent, string? json)
    {
        if (json is null) return null;
        try { return ["--settings", agent.ToolId == "agy" ? AgyStatusLine.WriteSettings(_options.DataDirectory, json) : ClaudeStatusLine.WriteSettings(_options.DataDirectory, json)]; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log("usage limits: " + (agent.ToolId == "agy" ? "Antigravity" : "Claude Code") + "'s settings could not be written: " + exception.Message);
            return null;
        }
    }

    /// <summary>
    /// What SicTerm passes an agent it starts: its settings, with the light theme among them where the terminal is to be light
    /// (Settings → Terminal background), whether they make SicTerm its status line, and how it is told of a light terminal, null
    /// for a dark one. An agent whose light theme goes into settings that could not be written stays dark. Off the UI thread:
    /// it reads the agent's own settings, which may lie on a slow path.
    /// </summary>
    /// <param name="lead">The pane gets SicTerm's tools: a Claude Code lead's settings hold the hooks that wake it, an Antigravity lead's the permissions for its waiting command, whether or not usage limits show. A Claude Code lead with settings of its own gets the hooks as a plugin.</param>
    private (string[]? Arguments, bool StatusLine, Sic.Core.Agents.LightLaunch? Light) LaunchSettings(Sic.Core.Agents.AgentDefinition agent, string directory, bool lead = false)
    {
        var statusLine = LimitSettings(agent, directory);
        var settings = !lead || agent.Host is not null || Sic.Core.Teams.TeamLaunch.HasSettingsOption(agent.Arguments) ? statusLine : agent.ToolId switch
        {
            "claude" => Sic.Core.Teams.TeamLaunch.ClaudeLeadSettings(statusLine, CliPath),
            "agy" => StandbySettings(agent, statusLine),
            _ => statusLine
        };
        var (arguments, light) = Sic.Core.Agents.LightLaunch.Compose(LightLaunchNoted(agent, directory), settings, json => SettingsArguments(agent, json));
        if (lead && agent is { ToolId: "claude", Host: null } && Sic.Core.Teams.TeamLaunch.HasSettingsOption(agent.Arguments))
        {
            try { arguments = Sic.Core.Teams.TeamLaunch.ClaudeLeadPlugin(ClaudeStatusLine.LimitsFolder(_options.DataDirectory), CliPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Diagnostics.Log("teams: a lead's hooks could not be written: " + exception.Message); }
        }
        return (arguments, statusLine is not null && arguments is not null, light);
    }

    /// <summary>The 8.3 form of a path with spaces, which both shells take unquoted; the path itself when Windows has none.</summary>
    private static string ShortPath(string path)
    {
        var buffer = new char[512];
        var length = GetShortPathName(path, buffer, buffer.Length);
        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : path;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, [Out] char[] shortPath, int length);

    /// <summary>Settings → Agents → Show usage limits: the groups come or go at once; Claude Code panes already running keep their status line.</summary>
    internal void SetShowUsageLimits(bool on)
    {
        _preferences.ShowUsageLimits = on;
        SavePreferences();
        _limitPanesShown = "-";
        FollowLimits();
    }

    /// <summary>Stops reading limits as SIC closes.</summary>
    private void StopLimits()
    {
        _limitsTimer?.Stop();
        StopWatching();
    }
}
