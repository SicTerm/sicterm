#if SICTERM_TEST_RIG
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Sessions;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Sic.Rig;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>
/// The isolated live test rig: compiled only into a build made with <c>-p:SicTermTestRig=true</c> (Sic.App.csproj leaves this file
/// out of every other build, and scripts\Build-Release.ps1 refuses a publish that carries it). Started with
/// <c>--data-dir &lt;scratch&gt;\data --rig-pipe sic-rig-&lt;32 hex&gt;</c> by tests\Sic.RigDriver, the window opens one named pipe of
/// the current user's alone, one client at a time, and answers a few line-delimited JSON calls, each carried out on the UI thread
/// as a click would be: <c>ping</c>, <c>configure_teams</c>, <c>open_pane</c>, <c>list_panes</c>, <c>send_input</c>,
/// <c>read_screen</c>, <c>read_comms</c>, <c>close_pane</c>, <c>probe_tool</c> and <c>quit</c>, and those of Rig\MainWindow.RigWsl.cs
/// for sub-agents in a WSL distribution and of Rig\MainWindow.RigRestart.cs for panes that are resumed after a restart. A request is
/// <c>{"id": "...", "method": "...", "params": {...}}</c>; the answer <c>{"id": "...", "ok": true, "result": ...}</c> or
/// <c>{"id": "...", "ok": false, "error": "...", "code": "...", "details": {...}}</c>. Settings it changes are changed in memory only,
/// never saved, and every folder it opens a pane in must lie inside the run's scratch folder (the data folder's parent) or, when the
/// driver gave one with <c>--rig-workspace</c>, inside the shared workspace that holds the rig's marker; never in the data folder.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The longest text a send_input carries, and the most screen text a read_screen returns.</summary>
    private const int RigMaxInput = 16 * 1024, RigMaxScreen = 256 * 1024;

    private CancellationTokenSource? _rigStop;

    /// <summary>The ceiling the rig answers a conversation's consent question with (configure_teams); null shows the question as usual.</summary>
    private string? _rigFirstSpawnTier;
    /// <summary>The rig's answer to each later question (allow, deny or rest); null shows the question as usual.</summary>
    private string? _rigSpawnAnswer;

    /// <summary>
    /// The delegation tools the run's agents may call (configure_teams' <c>tool_allowlist</c>, bare names); null allows all. Read on
    /// the pipe's threads by <see cref="RigGateTool"/>, so it is replaced whole, never changed in place.
    /// </summary>
    private volatile IReadOnlySet<string>? _rigToolAllowlist;

    /// <summary>The run's scratch folder: the data folder's parent, which also holds the workspace and %TEMP%.</summary>
    private string RigScratchRoot => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_options.DataDirectory)) ?? _options.DataDirectory;

    /// <summary>An error the driver can act on: a short code, the reason, and any facts behind it.</summary>
    private sealed class RigError(string code, string message, JsonObject? details = null) : Exception(message)
    {
        public string Code { get; } = code;
        public JsonObject? Details { get; } = details;
    }

    /// <summary>Called once the window has loaded: opens the rig pipe when the command line asked for it.</summary>
    private void StartRigIfRequested()
    {
        if (_options.RigPipe is not { } name) return;
        // A run in a fresh scratch data folder is a first run; the welcome film would cover the panes the rig drives. Memory only.
        _preferences.WelcomeSeen = WelcomeVersion;
        _rigStop = new CancellationTokenSource();
        Closed += (_, _) => StopRig();
        var stop = _rigStop.Token;
        _ = Task.Run(() => ServeRigAsync(name, stop));
        Diagnostics.Log("rig: control pipe open");
    }

    private void StopRig()
    {
        if (_rigStop is not { } stop) return;
        _rigStop = null;
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
        Diagnostics.Log("rig: control pipe closed");
    }

    /// <summary>
    /// The consent question's answer when the rig was told to give it: allowed, at that ceiling (read-only, ask, auto-edit or auto),
    /// not saved as the default. Under read-only, Codex starts as codex-read-only and every agent without a Read-only profile is
    /// refused, as the question itself would (TeamTiers.Resolve).
    /// </summary>
    private (bool Allowed, string Tier, bool SaveAsDefault)? RigFirstSpawnAnswer()
    {
        if (_rigFirstSpawnTier is not { } tier) return null;
        Diagnostics.Log("rig: first spawn allowed at " + tier);
        return (true, tier, false);
    }

    /// <summary>
    /// Called first by every call over SicTerm's control pipe (TeamCallAsync): a delegation tool the run's allowlist leaves out is
    /// refused there, before anything of it runs.
    /// </summary>
    private void RigGateTool(string paneId, string method)
    {
        if (RigRules.ToolAllowed(_rigToolAllowlist, method)) return;
        Diagnostics.Log("rig: " + paneId + " refused " + method + " (not in the run's tool allowlist)");
        throw new TeamRefusal(RigToolRefused, "The rig run's tool allowlist does not include " + method + ".");
    }

    /// <summary>The refusal a tool outside the run's allowlist gets.</summary>
    private const string RigToolRefused = "rig_tool_not_allowed";

    /// <summary>One server instance at a time, one client each, again after each client leaves, until the window closes.</summary>
    private async Task ServeRigAsync(string name, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                // FirstPipeInstance each time: the last instance is gone, so a pipe of this name that exists is someone else's.
                server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Diagnostics.Log("rig: the control pipe could not be opened: " + exception.Message);
                return;
            }
            await using (server)
            {
                try { await server.WaitForConnectionAsync(stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (IOException) { continue; }
                try { await ServeRigClientAsync(server, stop).ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException) { }
            }
        }
    }

    private async Task ServeRigClientAsync(NamedPipeServerStream stream, CancellationToken stop)
    {
        using var reader = new TeamLineReader(stream);
        while (!stop.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(stop).ConfigureAwait(false);
            if (line is null) return;
            if (line.Trim().Length == 0) continue;
            JsonObject? request = null;
            try { request = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { }
            var (answer, quit) = request is null
                ? (RigFailure(null, "bad_request", "The line is not a JSON object."), false)
                : await RigDispatchAsync(request).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString() + "\n");
            await stream.WriteAsync(bytes, stop).ConfigureAwait(false);
            await stream.FlushAsync(stop).ConfigureAwait(false);
            if (quit)
            {
                DispatcherQueue.TryEnqueue(async () =>
                {
                    try { await RigQuitAsync(); }
                    catch (Exception exception) { Diagnostics.Log("rig: quit failed: " + exception); }
                });
                return;
            }
        }
    }

    private static JsonObject RigFailure(JsonNode? id, string code, string message, JsonObject? details = null)
    {
        var answer = new JsonObject { ["id"] = id?.DeepClone(), ["ok"] = false, ["error"] = message, ["code"] = code };
        if (details is not null) answer["details"] = details;
        return answer;
    }

    private async Task<(JsonObject Answer, bool Quit)> RigDispatchAsync(JsonObject request)
    {
        var id = request["id"];
        var method = request["method"]?.GetValueKind() == JsonValueKind.String ? request["method"]!.GetValue<string>() : null;
        var parameters = request["params"] as JsonObject ?? new JsonObject();
        try
        {
            JsonNode? result = method switch
            {
                "ping" => await RigOnUi(() => Task.FromResult<JsonNode?>(RigPing())),
                "configure_teams" => await RigOnUi(() => Task.FromResult<JsonNode?>(RigConfigureTeams(parameters))),
                "open_pane" => await RigOnUi(() => RigOpenPaneAsync(parameters)),
                "list_panes" => await RigOnUi(() => Task.FromResult<JsonNode?>(RigListPanes())),
                "send_input" => await RigOnUi(() => RigSendInputAsync(parameters)),
                "read_screen" => await RigOnUi(() => RigReadScreenAsync(parameters)),
                "read_comms" => await RigOnUi(() => Task.FromResult<JsonNode?>(RigReadComms(parameters))),
                "close_pane" => await RigOnUi(() => RigClosePaneAsync(parameters)),
                "probe_tool" => RigProbeTool(parameters),
                "quit" => new JsonObject { ["quitting"] = true },
                null => throw new RigError("bad_request", "The request has no method."),
                _ => await (RigWslCall(method, parameters) ?? RigRestartCall(method, parameters) ?? throw new RigError("unknown_method", "Not a rig method: " + method + "."))
            };
            return (new JsonObject { ["id"] = id?.DeepClone(), ["ok"] = true, ["result"] = result }, method == "quit");
        }
        catch (RigError error) { return (RigFailure(id, error.Code, error.Message, error.Details), false); }
        catch (TeamRefusal refusal) { return (RigFailure(id, refusal.Reason, refusal.Message), false); }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException
            or FormatException or JsonException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            return (RigFailure(id, "failed", exception.Message), false);
        }
    }

    /// <summary>Runs <paramref name="work"/> on the UI thread, where the panes are.</summary>
    private Task<JsonNode?> RigOnUi(Func<Task<JsonNode?>> work)
    {
        var done = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_closing || !DispatcherQueue.TryEnqueue(async () =>
            {
                try { done.SetResult(await work()); }
                catch (Exception exception) { done.SetException(exception); }
            }))
            done.TrySetException(new RigError("closing", "SicTerm is closing."));
        return done.Task;
    }

    // ---- the calls ----

    private JsonObject RigPing() => new()
    {
        // Ready once agent detection has answered: before it, every agent is undecided and an agent pane would be refused.
        ["ready"] = !_detecting && _detectedAt != DateTimeOffset.MinValue,
        ["pid"] = Environment.ProcessId,
        ["data_dir"] = _options.DataDirectory,
        ["scratch_root"] = RigScratchRoot,
        ["workspace"] = _options.RigWorkspace,
        ["temp"] = Path.GetTempPath(),
        ["version"] = TeamVersion,
        ["cli"] = File.Exists(CliPath),
        ["allow_agent_teams"] = _preferences.AllowAgentTeams,
        ["agents"] = new JsonArray([.. WindowsAgents.Where(agent => AgentOn(agent.Id)).Select(agent => (JsonNode?)JsonValue.Create(agent.Id))])
    };

    /// <summary>
    /// Settings → SicTeams for this run alone, in memory: Let agents direct other panes on (or off with <c>allow_agent_teams: false</c>),
    /// and either a Mode (<c>mode</c>: read-only, ask, auto-edit or auto, or a word of before, safe-ask or safe-auto), the default ceiling with every built-in SicTerm vouches for on and no other
    /// profile, or an explicit list of the profiles agents may start (<c>allow_profiles</c>) with the default ceiling at Ask, and, with <c>auto_approve_first_spawn</c> (read-only, ask, auto-edit or auto), the consent question answered
    /// Allow at that ceiling. Later questions use <c>spawn_answer</c> (allow, deny, rest), defaulting to allow with an automatic
    /// first answer. With <c>tool_allowlist</c>, the delegation tools agents may call, every other one refused at the pipe
    /// (<see cref="RigGateTool"/>); refused as <c>unsupported</c> when it leaves out a tool sic.exe answers without SicTerm
    /// (<see cref="RigRules.CheckEnforceableAllowlist"/>). Each call states the whole setup: an answer tier or allowlist it leaves out
    /// (or gives as null) is cleared, never kept from an earlier call.
    /// </summary>
    private JsonObject RigConfigureTeams(JsonObject parameters)
    {
        var allow = parameters["allow_agent_teams"] is JsonValue on && on.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? on.GetValue<bool>() : true;
        var mode = Text(parameters, "mode");
        var listed = parameters["allow_profiles"];
        if (mode is not null && listed is not null) throw new RigError("bad_request", "Give mode or allow_profiles, not both.");
        var modes = TeamTiers.Choices.Union(TeamModes.Presets).ToList();
        if (mode is not null && !modes.Contains(mode)) throw new RigError("bad_request", "mode is one of " + string.Join(", ", modes) + ".");
        List<string>? ids = null;
        if (listed is not null)
        {
            if (listed is not JsonArray array) throw new RigError("bad_request", "allow_profiles is a list of profile ids.");
            ids = [];
            var known = Profiles.Select(profile => profile.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in array)
            {
                var profileId = item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null;
                // Named one by one: never a wildcard, never a profile SicTerm does not have.
                if (profileId is null || !TeamProfiles.IsWellFormedId(profileId) || !known.Contains(profileId))
                    throw new RigError("bad_request", "allow_profiles names no such profile: " + (item?.ToJsonString() ?? "null") + ".");
                // By id only a profile SicTerm vouches for: the built-in it is named after, on that built-in's tool (TeamModes.Vouched).
                if (!TeamModes.Vouched(Profiles.First(profile => profile.Id == profileId), ToolOfAgent))
                    throw new RigError("bad_request", "allow_profiles names a profile changed from its built-in definition, or whose agent starts another tool: " + profileId + ".");
                ids.Add(profileId);
            }
        }
        IReadOnlySet<string>? allowlist = null;
        if (parameters["tool_allowlist"] is { } toolsNode && toolsNode.GetValueKind() != JsonValueKind.Null)
        {
            if (toolsNode is not JsonArray toolArray) throw new RigError("bad_request", "tool_allowlist is a list of delegation tool names.");
            var tools = toolArray.Select(item => item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null).ToList();
            if (RigRules.CheckEnforceableAllowlist(tools) is { } refused)
                throw new RigError(refused.StartsWith("unsupported", StringComparison.Ordinal) ? "unsupported" : "bad_request", refused);
            allowlist = tools.Select(tool => RigRules.BareTool(tool!)).ToHashSet(StringComparer.Ordinal);
        }
        string? tier = null;
        if (parameters["auto_approve_first_spawn"] is { } asked && asked.GetValueKind() != JsonValueKind.Null)
        {
            tier = asked.GetValueKind() == JsonValueKind.String ? asked.GetValue<string>() : null;
            if (tier is null || !TeamTiers.Choices.Contains(tier)) throw new RigError("bad_request", "auto_approve_first_spawn is one of " + string.Join(", ", TeamTiers.Choices) + ", or null.");
        }
        var spawnAnswer = Text(parameters, "spawn_answer");
        if (parameters["spawn_answer"] is not null && spawnAnswer is not ("allow" or "deny" or "rest"))
            throw new RigError("bad_request", "spawn_answer is allow, deny, rest or null.");
        // Memory only: nothing here calls SavePreferences, and the data folder is the run's own scratch copy besides.
        _preferences.AllowAgentTeams = allow;
        WakeSwitchesChanged();
        if (mode is not null) _preferences.TeamProfiles = [.. Profiles.Select(profile => profile with { AllowSpawn = TeamModes.Vouched(profile, ToolOfAgent) })];
        if (ids is not null) _preferences.TeamProfiles = [.. Profiles.Select(profile => profile with { AllowSpawn = ids.Contains(profile.Id) })];
        if (mode is not null || ids is not null) _preferences.TeamDefaultCeiling = TeamTiers.CeilingOf(mode ?? TeamModes.SafeAsk);
        // Each call states the whole rig setup: what it leaves out is cleared, so an earlier call's answer or allowlist never carries over.
        _rigFirstSpawnTier = tier;
        _rigSpawnAnswer = spawnAnswer ?? (tier is null ? null : "allow");
        _rigToolAllowlist = allowlist;
        _teamModeChanged?.Invoke();
        RefreshSettingsSummaries();
        Diagnostics.Log($"rig: teams {(allow ? "on" : "off")}, mode {TeamModeNow}, first spawn {(_rigFirstSpawnTier ?? "asked")}, tools {(_rigToolAllowlist is { } shown ? string.Join(" ", shown.Order(StringComparer.Ordinal)) : "all")}");
        return new JsonObject
        {
            ["allow_agent_teams"] = _preferences.AllowAgentTeams,
            ["mode"] = TeamModeNow,
            ["allowed_profiles"] = new JsonArray([.. Profiles.Where(profile => profile.AllowSpawn).Select(profile => (JsonNode?)JsonValue.Create(profile.Id))]),
            ["auto_approve_first_spawn"] = _rigFirstSpawnTier,
            ["spawn_answer"] = _rigSpawnAnswer,
            ["tool_allowlist"] = _rigToolAllowlist is { } held ? new JsonArray([.. held.Order(StringComparer.Ordinal).Select(tool => (JsonNode?)JsonValue.Create(tool))]) : null
        };
    }

    /// <summary>
    /// A new tab with one pane: <c>agent</c> "shell" or an agent id from Settings → Agents, in <c>folder</c>, which must exist inside
    /// the scratch folder, outside the data folder, with no junction or link on its way; <c>direct</c> turns the pane's Direct on
    /// (it must have been started with SicTerm's tools). For "shell" alone, <c>extra_args</c> replaces the shell's arguments (pwsh's
    /// own options, such as -NoProfile) and <c>prompt</c> is typed into it with Enter once it runs.
    /// </summary>
    private async Task<JsonNode?> RigOpenPaneAsync(JsonObject parameters)
    {
        var agent = Text(parameters, "agent") ?? throw new RigError("bad_request", "open_pane needs agent: \"shell\" or an agent id.");
        var folder = RigFolder(Text(parameters, "folder") ?? throw new RigError("bad_request", "open_pane needs folder."));
        var direct = parameters["direct"] is JsonValue d && d.GetValueKind() == JsonValueKind.True;
        var prompt = Text(parameters, "prompt");
        string[]? extra = null;
        if (parameters["extra_args"] is { } extraNode)
        {
            if (extraNode is not JsonArray list || list.Count > 32 || list.Any(item => item?.GetValueKind() != JsonValueKind.String || item.GetValue<string>().Contains('\0')))
                throw new RigError("bad_request", "extra_args is a list of at most 32 strings.");
            extra = [.. list.Select(item => item!.GetValue<string>())];
        }
        if (agent != "shell" && (prompt is not null || extra is not null))
            throw new RigError("shell_only", "prompt and extra_args are for a shell pane only; send an agent its turn with send_input.");
        if (prompt is { Length: > RigMaxInput }) throw new RigError("bad_request", "prompt is longer than " + RigMaxInput + " characters.");
        if (agent != "shell" && !WindowsAgents.Any(item => item.Id == agent))
            throw new RigError("unknown_agent", "No agent " + agent + " in Settings → Agents.", new JsonObject { ["agents"] = new JsonArray([.. WindowsAgents.Select(item => (JsonNode?)JsonValue.Create(item.Id))]) });
        // An agent that leads only through SicTerm's plugin (Antigravity, by whatever id), which must start this very copy's sic.exe.
        if (_preferences.AllowAgentTeams && _preferences.Agents.FirstOrDefault(item => item.Id == agent) is { } leadsVia && AgentAdapters.Of(leadsVia).LeadChannel == LeadChannel.Plugin)
            RigCheckAgyPlugin();

        SessionPane pane;
        if (agent == "shell" && extra is not null) pane = await RigStartShellAsync(folder, extra);
        else pane = await StartNewAsync(agent, folder) ?? throw new RigError("not_started", "The pane did not start: it closed, or SicTerm is quitting.");
        try
        {
            if (direct)
            {
                if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { Equipped: true } team)
                    throw new RigError("not_equipped", "direct was asked for, but the pane was not started with SicTerm's tools: teams are off, the agent cannot lead, cli\\sic.exe is missing beside SicTerm.exe, or Antigravity's plugin is not installed for this copy.",
                        new JsonObject { ["allow_agent_teams"] = _preferences.AllowAgentTeams, ["cli"] = File.Exists(CliPath) });
                if (!team.DirectOn) pane.ClickDirect();
            }
            if (prompt is not null && pane.Terminal is { } terminal)
            {
                pane.Proof.Entered(Sic.Core.Terminals.DraftSubmit.Text, blocked: false, DateTimeOffset.UtcNow);
                await terminal.WriteAsync(prompt);
                await Task.Delay(Sic.Core.Agents.AgentExit.EnterPause);
                await terminal.WriteAsync("\r");
            }
        }
        catch
        {
            if (HostOf(pane) is { } host) await ClosePaneAsync(host, pane, decided: true);
            throw;
        }
        var shown = _paneTeams.GetValueOrDefault(pane.Descriptor.Id);
        Diagnostics.Log($"rig: opened {pane.Descriptor.Id} ({agent}{(direct ? ", direct" : "")})");
        return new JsonObject
        {
            ["pane_id"] = pane.Descriptor.Id, ["team_name"] = TeamPaneName(pane.Descriptor.Id), ["agent"] = agent, ["folder"] = folder,
            ["direct"] = shown is { Equipped: true, DirectOn: true }, ["equipped"] = shown?.Equipped == true, ["session_id"] = pane.Descriptor.SessionId
        };
    }

    /// <summary>
    /// The folder made full, once it exists inside the scratch folder or the shared workspace (<c>--rig-workspace</c>, whose marker
    /// must still be there), outside the data folder, with no reparse point on its way.
    /// </summary>
    private string RigFolder(string folder)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { throw new RigError("bad_folder", "Not a folder path: " + exception.Message); }
        var inScratch = RigRules.IsInside(RigScratchRoot, full);
        var inWorkspace = _options.RigWorkspace is { } workspace && RigRules.IsInside(workspace, full);
        if (!(inScratch || inWorkspace) || RigRules.IsInside(_options.DataDirectory, full))
            throw new RigError("bad_folder", "The folder must lie inside the run's scratch folder or its shared workspace, and outside its data folder.",
                new JsonObject { ["folder"] = full, ["scratch_root"] = RigScratchRoot, ["workspace"] = _options.RigWorkspace });
        // The shared workspace once more, as at launch: still the rig's (its marker there), still no junction or link at or above it.
        if (inWorkspace && !inScratch && RigRules.CheckWorkspaceMarker(_options.RigWorkspace!) is { } unowned)
            throw new RigError("bad_folder", unowned, new JsonObject { ["folder"] = full, ["workspace"] = _options.RigWorkspace });
        // Checked on its own too, whatever the launch let through: no pane ever opens in or above SicTerm's own data folders.
        foreach (var production in RigRules.ProtectedFolders(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
            if (RigRules.Overlaps(production, full)) throw new RigError("bad_folder", "The folder overlaps SicTerm's own data folder.", new JsonObject { ["folder"] = full, ["protected"] = production });
        if (!Directory.Exists(full)) throw new RigError("bad_folder", "The folder does not exist.", new JsonObject { ["folder"] = full });
        if (RigRules.FindReparsePoint(full) is { } reparse) throw new RigError("bad_folder", "The folder is at or under a junction or link.", new JsonObject { ["folder"] = full, ["reparse_point"] = reparse });
        return full;
    }

    /// <summary>
    /// Antigravity's plugin, checked exactly rather than by its state alone: installed, on, its MCP server starting this copy's
    /// cli\sic.exe with <c>mcp --plugin</c>, and its rules file SicTerm's own. Anything else is refused with what was found, never
    /// passed over: a plugin that starts another copy's sic.exe would have the lead's calls answered by that copy.
    /// </summary>
    private static void RigCheckAgyPlugin()
    {
        var folder = AgyPlugin.InstalledFolder(UserProfile);
        var state = AgyPlugin.State(UserProfile, CliPath);
        string? command = null;
        string[] args = [];
        try
        {
            var config = Path.Combine(folder, "mcp_config.json");
            if (File.Exists(config) && JsonNode.Parse(File.ReadAllText(config))?["mcpServers"]?[AgyPlugin.Name] is JsonObject server)
            {
                command = server["command"]?.GetValueKind() == JsonValueKind.String ? server["command"]!.GetValue<string>() : null;
                args = server["args"] is JsonArray list ? [.. list.Select(item => item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : "")] : [];
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        var rulesPath = AgyPlugin.RulesPath(folder);
        bool rulesMatch;
        try { rulesMatch = File.Exists(rulesPath) && File.ReadAllText(rulesPath).ReplaceLineEndings("\n") == AgyPlugin.Rules; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { rulesMatch = false; }
        var commandMatches = command is not null && string.Equals(Path.GetFullPath(command), Path.GetFullPath(CliPath), StringComparison.OrdinalIgnoreCase);
        var argsMatch = args.SequenceEqual(["mcp", "--plugin"], StringComparer.Ordinal);
        if (state == AgyPluginState.Installed && commandMatches && argsMatch && rulesMatch) return;
        var why = state switch
        {
            AgyPluginState.Absent => "Antigravity's sicterm plugin is not installed.",
            AgyPluginState.Elsewhere => "Antigravity's sicterm plugin points elsewhere: it starts another sic.exe than this rig build's.",
            AgyPluginState.Disabled => "Antigravity's sicterm plugin is disabled.",
            AgyPluginState.Outdated => "Antigravity's sicterm plugin's rules or hook are missing or not this build's.",
            _ => !argsMatch ? "Antigravity's sicterm plugin does not start sic.exe with mcp --plugin." : "Antigravity's sicterm plugin does not match this rig build."
        };
        throw new RigError("agy_plugin_mismatch", why + " Install it for this copy in Settings → SicTeams before an Antigravity lead runs in the rig.", new JsonObject
        {
            ["state"] = state.ToString(), ["expected_command"] = CliPath, ["command"] = command, ["expected_args"] = new JsonArray("mcp", "--plugin"),
            ["args"] = new JsonArray([.. args.Select(arg => (JsonNode?)JsonValue.Create(arg))]), ["rules_match"] = rulesMatch
        });
    }

    /// <summary>A shell pane in a tab of its own, started with <paramref name="arguments"/> as pwsh's options instead of Settings'.</summary>
    private async Task<SessionPane> RigStartShellAsync(string folder, IReadOnlyList<string> arguments)
    {
        if (LiveOrStarting() >= ResumeAll.LiveLimit) throw new RigError("limit", $"The limit is {ResumeAll.LiveLimit} panes running at once across a workspace's tabs.");
        var saved = new SavedPane(Guid.NewGuid().ToString("N"), "shell", NewTitle("shell", folder), folder, "");
        var made = CreateTab(new SavedTab(Guid.NewGuid().ToString("N"), saved.Title, [saved]));
        var pane = made.Panes[0];
        PlaceTab(made);
        SetActivePane(pane);
        try { await StartTerminalAsync(pane, CreateShellRequest(arguments, folder) with { Light = LightTerminals }, new StartRequest("a rig shell", DateTimeOffset.UtcNow)); }
        catch
        {
            if (HostOf(pane) is { } host) await ClosePaneAsync(host, pane, decided: true);
            throw;
        }
        return pane;
    }

    /// <summary>
    /// Whether a call of <c>method</c> over SicTerm's control pipe would pass the run's tool allowlist: answered by
    /// <see cref="RigGateTool"/> itself, the very check TeamCallAsync makes first, so a run can prove its allowlist is enforced.
    /// </summary>
    private JsonObject RigProbeTool(JsonObject parameters)
    {
        var method = Text(parameters, "method") ?? throw new RigError("bad_request", "probe_tool needs method.");
        try { RigGateTool("probe", method); return new JsonObject { ["method"] = method, ["allowed"] = true }; }
        catch (TeamRefusal refusal) { return new JsonObject { ["method"] = method, ["allowed"] = false, ["refused"] = refusal.Reason, ["message"] = refusal.Message }; }
    }

    private JsonArray RigListPanes()
    {
        var panes = new JsonArray();
        foreach (var pane in AllPanes)
        {
            var id = pane.Descriptor.Id;
            var team = _paneTeams.GetValueOrDefault(id);
            var orphan = _orphans.TryGetValue(id, out var was) ? was : default((string LeadId, string Role)?);
            var turns = new JsonArray();
            foreach (var turn in team?.Turns?.Turns ?? [])
                turns.Add(new JsonObject { ["id"] = turn.Id, ["status"] = turn.Status.ToString().ToLowerInvariant(), ["started_at"] = turn.StartedAt.ToString("O"), ["ended_at"] = turn.EndedAt?.ToString("O") });
            panes.Add(new JsonObject
            {
                ["pane_id"] = id,
                ["team_name"] = TeamPaneName(id),
                ["agent"] = pane.Descriptor.AgentId,
                ["role"] = team?.Role ?? orphan?.Role,
                ["lead_id"] = team?.LeadId,
                ["orphan_of"] = orphan?.LeadId,
                ["title"] = pane.Descriptor.CustomTitle ?? pane.Descriptor.Title,
                ["folder"] = pane.Descriptor.WorkingDirectory,
                ["is_running"] = pane.IsRunning,
                ["equipped"] = team?.Equipped == true,
                ["direct"] = team is { Equipped: true, DirectOn: true },
                // The tools check (TeamToolsCheck): pending, connected or missing; null for a pane SicTerm gave no tools.
                ["tools"] = team?.Tools?.Verdict.ToString().ToLowerInvariant(),
                ["confirmed"] = team?.Confirmed == true,
                ["approved_tier"] = team?.ApprovedTier,
                ["profile"] = team?.Profile?.Id,
                ["state"] = team?.Turns?.State.ToString().ToLowerInvariant(),
                ["control"] = team?.Turns?.Control.ToString().ToLowerInvariant(),
                ["model"] = team?.Turns?.Model ?? team?.Profile?.Model,
                ["turns"] = turns,
                ["session_id"] = pane.Descriptor.SessionId
            });
        }
        return panes;
    }

    private SessionPane RigPane(JsonObject parameters)
    {
        var id = Text(parameters, "pane_id") ?? throw new RigError("bad_request", "pane_id is required.");
        return PaneById(id) ?? throw new RigError("no_pane", "No pane " + id + ".");
    }

    /// <summary>Text typed into the pane as the user's keys are, through its terminal page, so a sub-agent's state follows as it would for the user; <c>enter</c> presses Enter after a pause: the key, since a carriage return that no key sent is not taken for the user's Enter (input.ts). With <c>until_working</c>, for a pane at rest, Enter is pressed again, up to twice, while its agent reports no work, as a lead's send does (SendAsync); an error when it never does.</summary>
    private async Task<JsonNode?> RigSendInputAsync(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        var text = Text(parameters, "text") ?? "";
        var enter = parameters["enter"] is JsonValue e && e.GetValueKind() == JsonValueKind.True;
        if (text.Length > RigMaxInput) throw new RigError("bad_request", "text is longer than " + RigMaxInput + " characters.");
        var untilWorking = parameters["until_working"] is JsonValue u && u.GetValueKind() == JsonValueKind.True;
        if (text.Length == 0 && !enter) throw new RigError("bad_request", "send_input needs text, enter or both.");
        if (untilWorking && !enter) throw new RigError("bad_request", "until_working needs enter.");
        if (pane.Terminal is not { IsRunning: true } terminal) throw new RigError("not_running", "The pane is not running.");
        await RigShowAsync(pane, terminal, typing: true);
        if (untilWorking) await RigSubmitAsync(pane, terminal, text);
        else
        {
            if (text.Length > 0) await terminal.SendFromRendererAsync(text);
            if (enter)
            {
                if (text.Length > 0) await Task.Delay(Sic.Core.Agents.AgentExit.EnterPause);
                await terminal.PressKeyAsync("Enter");
            }
        }
        return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["sent"] = text.Length, ["enter"] = enter };
    }

    /// <summary>send_input's <c>until_working</c> (<see cref="RigEnter"/>), all of it on the UI thread, where the pane's reports arrive.</summary>
    private static async Task RigSubmitAsync(SessionPane pane, TerminalView terminal, string text)
    {
        var submit = new RigEnter(() => pane.IsRunning && ReferenceEquals(pane.Terminal, terminal));
        void Reported(SessionPane _, ProgramStatus status) { if (status.Id is null) submit.Reported(status.State.ToString()); }
        // Listening before anything is typed, and then the state the pane already shows, so no report falls between the two.
        pane.ProgramReported += Reported;
        try
        {
            if (pane.Presence.Reported is { } standing) submit.Reported(standing.ToString());
            var (outcome, presses) = await submit.SubmitAsync(text.Length == 0 ? null : () => terminal.SendFromRendererAsync(text), () => terminal.PressKeyAsync("Enter"),
                Sic.Core.Agents.AgentExit.EnterPause, Sic.Core.Agents.AgentExit.EnterRetry, SendEnterRetries, Sic.Core.Agents.AgentExit.EnterRetry * 5);
            Diagnostics.Log($"rig: {pane.Descriptor.Id} Enter pressed {presses} time(s); {outcome}");
            if (outcome is RigEnter.Working or RigEnter.Blocked) return;
            throw outcome switch
            {
                RigEnter.Stopped => new RigError("not_running", "The pane stopped before its agent began work."),
                RigEnter.NotAtRest => new RigError("not_at_rest", "The agent was not at rest (" + submit.Seen + "); Enter was not pressed."),
                RigEnter.Error => new RigError("agent_error", "The agent reported an error after Enter."),
                _ => new RigError("not_submitted", "The agent reported no work after Enter was pressed " + presses + " times.")
            };
        }
        finally { pane.ProgramReported -= Reported; }
    }

    private static readonly TimeSpan RigPageLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Shows the pane's tab before its page is read or typed into. One that was never shown has no page, and would be waited for without end; a
    /// hidden one is behind what its agent draws, since the browser holds back its timers.
    /// </summary>
    /// <param name="typing">The call stands for the user typing in the pane, who went to it; reading it chooses nothing.</param>
    private async Task RigShowAsync(SessionPane pane, TerminalView terminal, bool typing = false)
    {
        if (HostOf(pane) is { } host && !ReferenceEquals(SelectedHost, host)) { if (typing) GoToPane(pane); else ShowPickedPane(pane); }
        try { await terminal.Ready.WaitAsync(RigPageLimit); }
        catch (TimeoutException) { throw new RigError("not_shown", "The pane's page did not load within " + RigPageLimit.TotalSeconds + " seconds."); }
    }

    private async Task<JsonNode?> RigReadScreenAsync(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        if (pane.Terminal is not { } terminal) throw new RigError("not_running", "The pane has no terminal.");
        await RigShowAsync(pane, terminal);
        var text = await terminal.ReadScreenAsync();
        var truncated = text.Length > RigMaxScreen;
        return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["is_running"] = pane.IsRunning, ["text"] = truncated ? text[^RigMaxScreen..] : text, ["truncated"] = truncated };
    }

    /// <summary>Team Comms' lines, every lead's or <c>lead_id</c>'s, oldest first, after <c>since_id</c>, the newest <c>limit</c> (100, at most 300).</summary>
    private JsonObject RigReadComms(JsonObject parameters)
    {
        var onlyLead = Text(parameters, "lead_id");
        var since = parameters["since_id"] is JsonValue s && s.TryGetValue<long>(out var after) ? after : 0;
        var limit = parameters["limit"] is JsonValue l && l.TryGetValue<int>(out var asked) ? Math.Clamp(asked, 1, TeamCommsLog.MaxEntries) : 100;
        var leads = AllPanes.Select(pane => pane.Descriptor.Id).Concat(_orphans.Values.Select(orphan => orphan.LeadId)).Distinct(StringComparer.Ordinal)
            .Where(lead => (onlyLead is null || lead == onlyLead) && _comms.Has(lead));
        var entries = leads.SelectMany(lead => _comms.Of(lead).Select(entry => (Lead: lead, Entry: entry)))
            .Where(item => item.Entry.Id > since).OrderBy(item => item.Entry.Id).ToList();
        var array = new JsonArray();
        foreach (var (lead, entry) in entries.Skip(Math.Max(0, entries.Count - limit)))
        {
            var child = _paneTeams.GetValueOrDefault(entry.ChildId);
            array.Add(new JsonObject
            {
                ["id"] = entry.Id, ["at"] = entry.At.ToString("O"), ["kind"] = entry.Kind.ToString(), ["lead_id"] = lead, ["child_id"] = entry.ChildId,
                ["role"] = entry.Role, ["profile"] = entry.Profile ?? child?.Profile?.Id, ["turn"] = entry.Turn, ["text"] = entry.Text,
                ["via"] = entry.Via, ["model"] = entry.Model, ["detail"] = entry.Detail
            });
        }
        return new JsonObject { ["entries"] = array, ["last_id"] = entries.Count == 0 ? since : entries[^1].Entry.Id };
    }

    private async Task<JsonNode?> RigClosePaneAsync(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        var id = pane.Descriptor.Id;
        if (HostOf(pane) is { } host) await ClosePaneAsync(host, pane, decided: true);
        Diagnostics.Log("rig: closed " + id);
        return new JsonObject { ["pane_id"] = id, ["closed"] = PaneById(id) is null };
    }

    /// <summary>Every running pane asked to exit as a Quit's Exit cleanly does, then the window closed, which ends SicTerm.</summary>
    private async Task RigQuitAsync()
    {
        Diagnostics.Log("rig: quit");
        FreezeTeamRecords();
        _exitDecided = true;
        var running = AllPanes.Where(pane => pane.IsRunning).ToArray();
        // How many were still running after they were asked, and are ended by force: a run's driver reads it once SicTerm has ended.
        var forced = running.Length > 0 ? await ExitPanesAsync(running) : 0;
        Diagnostics.Log(RigRules.QuitForced + forced);
        Diagnostics.Log(RigRules.QuitByHost + running.Count(pane => pane.EndedByHost));
        await CloseAsync(force: true);
    }
}
#endif
