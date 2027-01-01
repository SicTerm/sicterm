#if SICTERM_TEST_RIG
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.State;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>
/// The test rig's calls for a lead on this PC whose sub-agents run in a WSL distribution (tests\Sic.RigDriver, <c>--wsl-teams</c>):
/// <c>wsl_enable</c>, <c>wsl_folders</c>, <c>wsl_state</c>, <c>wsl_reconnect</c>, <c>wsl_usage</c>, <c>wsl_leaks</c>, <c>wsl_disable</c>,
/// <c>open_lead</c>, <c>team_call</c> and <c>set_control</c>. Each does what its button or a lead's tool does, by the same method. The lead is
/// a stand-in, a shell pane that holds a lead's place, so that no agent is started, asked or paid for on this PC: what it calls is SicTerm's
/// own answer to a lead (<see cref="TeamCallAsync"/>), and only the way from a real lead's tool to it is left out.
/// </summary>
internal sealed partial class MainWindow
{
    private const int RigMaxFolders = 16;
    private static readonly TimeSpan RigLinuxLimit = TimeSpan.FromSeconds(20);

    /// <summary>The calls a stand-in lead makes. The hooks' own calls are the agents' alone.</summary>
    private static readonly HashSet<string> RigTeamCalls = new(StringComparer.Ordinal)
        { TeamProtocol.List, TeamProtocol.Spawn, TeamProtocol.Wait, TeamProtocol.Read, TeamProtocol.Send, TeamProtocol.Close, TeamProtocol.EndTurn, TeamProtocol.Tasks, TeamProtocol.Checkpoint };

    private readonly HashSet<string> _rigLeads = new(StringComparer.Ordinal);

    /// <summary>The rig's calls that are of a distribution or a stand-in lead; null for any other method.</summary>
    private Task<JsonNode?>? RigWslCall(string? method, JsonObject parameters) => method switch
    {
        "wsl_enable" => RigOnUi(() => RigWslEnableAsync(RigHost(parameters))),
        "wsl_folders" => RigOnUi(() => Task.FromResult<JsonNode?>(RigWslFolders(RigHost(parameters), parameters))),
        "wsl_state" => RigOnUi(() => Task.FromResult<JsonNode?>(RigWslState(RigHost(parameters)))),
        "wsl_reconnect" => RigOnUi(async () => { var host = RigHost(parameters); await ReconnectWslAsync(host); return RigWslState(host); }),
        "wsl_usage" => RigOnUi(() => Task.FromResult<JsonNode?>(RigWslUsage(parameters))),
        "wsl_leaks" => RigOnUi(() => RigWslLeaksAsync(parameters)),
        "wsl_disable" => RigOnUi(() => RigWslDisableAsync(RigHost(parameters))),
        "open_lead" => RigOnUi(() => RigOpenLeadAsync(parameters)),
        "set_control" => RigOnUi(() => Task.FromResult<JsonNode?>(RigSetControl(parameters))),
        // Off the UI thread, as a lead's call comes in: a wait would hold the window up.
        "team_call" => RigTeamCallAsync(parameters),
        _ => null
    };

    private static HostTarget RigHost(JsonObject parameters) => Text(parameters, "distribution") is { } name && HostTarget.IsValidName(name)
        ? HostTarget.Wsl(name) : throw new RigError("bad_request", "distribution is a WSL distribution's name.");

    /// <summary>
    /// Settings' Enable, for a distribution that is off, with the agents found there. The proofs of its launches are kept from here on for
    /// <c>wsl_leaks</c>. Auto-Wake is off for the run: the stand-in lead is not to be woken.
    /// </summary>
    private async Task<JsonNode?> RigWslEnableAsync(HostTarget host)
    {
        if (WslHostOf(host) is not null) throw new RigError("already_on", host + " is on already.");
        _preferences.TeamAutoWake = false;
        WakeSwitchesChanged();
        await RefreshWslAsync();
        _wslCheckLaunches = [];
        await InstallFromSettingsAsync(host, WslAccessReason.Enable);
        if (_wslErrors.GetValueOrDefault(host) is { } trouble) throw new RigError("not_enabled", trouble);
        if (WslHostOf(host) is not { Enabled: true } saved) throw new RigError("not_enabled", host + " was not turned on.");
        var answer = RigWslState(host);
        answer["helper"] = saved.Installation.Folder;
        answer["agents"] = new JsonObject([.. (_wslReports.GetValueOrDefault(host)?.Tools ?? []).Select(tool => KeyValuePair.Create(tool.ToolId, (JsonNode?)JsonValue.Create(tool.Status)))]);
        Diagnostics.Log("rig: " + host + " enabled");
        return answer;
    }

    /// <summary>The distribution's folders added to SicTerm, whole: those of an earlier call go. In memory, in the run's own settings.</summary>
    private JsonObject RigWslFolders(HostTarget host, JsonObject parameters)
    {
        if (parameters["folders"] is not JsonArray { Count: <= RigMaxFolders } listed) throw new RigError("bad_request", "folders is a list of at most " + RigMaxFolders + " full paths.");
        var keys = new List<string>();
        foreach (var item in listed)
        {
            var path = item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null;
            if (path is null || !path.StartsWith('/') || HostPath.KeyOf(host, path) is not { Length: > 0 } key) throw new RigError("bad_folder", "Not a full path in " + host + ": " + (item?.ToJsonString() ?? "null") + ".");
            keys.Add(key);
        }
        _preferences.Folders = [.. Folders.Where(folder => !HostPath.NamesHost(folder)), .. keys];
        return new JsonObject { ["folders"] = new JsonArray([.. keys.Select(key => (JsonNode?)JsonValue.Create(key))]) };
    }

    /// <summary>How the distribution stands. Its instance is known before it is on: a run notes it before there is anything to take out.</summary>
    private JsonObject RigWslState(HostTarget host) => new()
    {
        ["host"] = host.ToString(), ["on"] = WslHostOf(host) is { Enabled: true }, ["instance"] = _bridges.InstanceOn(host),
        ["bridge"] = WslHostOf(host) is null ? null : _bridges.StateOf(host).ToString(), ["error"] = _wslErrors.GetValueOrDefault(host)
    };

    /// <summary>
    /// A stand-in lead: a shell in <c>folder</c> (<see cref="RigFolder"/>) with the place of a Claude Code lead that has its tools and Direct on. Its
    /// session is never known, so each start is asked about, and answered as configure_teams said.
    /// </summary>
    private async Task<JsonNode?> RigOpenLeadAsync(JsonObject parameters)
    {
        var folder = RigFolder(Text(parameters, "folder") ?? throw new RigError("bad_request", "open_lead needs folder."));
        if (!_preferences.AllowAgentTeams) throw new RigError("teams_off", "open_lead needs configure_teams first.");
        var pane = await RigStartShellAsync(folder, ["-NoLogo", "-NoProfile"]);
        var id = pane.Descriptor.Id;
        // A sub-agent's record names its lead's history folder, which every agent's pane has and a shell's has not.
        if (_preferences.Agents.FirstOrDefault(agent => agent.Id == "claude") is { } its) pane.UpdateIdentity(pane.Descriptor with { HistoryDirectory = its.HistoryDirectory });
        _paneTeams[id] = new PaneTeam { Token = TeamIds.NewToken(), Tool = "claude", Equipped = true, DirectOn = true, LaunchedAt = DateTimeOffset.UtcNow };
        _commsAgents[id] = "claude";
        _rigLeads.Add(id);
        ShowTeamBadges(pane);
        TeamChanged(id);
        Diagnostics.Log("rig: opened " + id + " (a stand-in lead)");
        return new JsonObject { ["pane_id"] = id, ["team_name"] = TeamPaneName(id), ["folder"] = folder };
    }

    /// <summary>One of a lead's calls, by a stand-in lead. A sub-agent's answer names its pane as leads do; <c>pane_id</c> beside it is the rig's own name for it.</summary>
    private async Task<JsonNode?> RigTeamCallAsync(JsonObject parameters)
    {
        var lead = Text(parameters, "pane_id") ?? throw new RigError("bad_request", "team_call needs pane_id.");
        var method = Text(parameters, "method") is { } named && RigTeamCalls.Contains(named) ? named : throw new RigError("bad_request", "team_call's method is one of " + string.Join(", ", RigTeamCalls.Order(StringComparer.Ordinal)) + ".");
        await RigOnUi(() => _rigLeads.Contains(lead) && PaneById(lead) is not null ? Task.FromResult<JsonNode?>(null) : throw new RigError("not_a_lead", "Not a pane open_lead made: " + lead + "."));
        var answer = await TeamCallAsync(lead, method, parameters["params"] as JsonObject ?? new JsonObject(), _lifetime.Token).ConfigureAwait(false);
        if (method != TeamProtocol.Spawn || answer is not JsonObject started) return answer;
        return await RigOnUi(() =>
        {
            started["pane_id"] = AllPanes.FirstOrDefault(pane => TeamPaneName(pane.Descriptor.Id) == Text(started, "pane"))?.Descriptor.Id;
            return Task.FromResult<JsonNode?>(started);
        }).ConfigureAwait(false);
    }

    /// <summary>The pane menu's Take over and Hand back.</summary>
    private JsonObject RigSetControl(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        var to = Text(parameters, "to");
        if (to is not ("user" or "lead")) throw new RigError("bad_request", "to is user or lead.");
        pane.RequestTeamControl(takeOver: to == "user");
        return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["control"] = _paneTeams.GetValueOrDefault(pane.Descriptor.Id)?.Turns?.Control.ToString().ToLowerInvariant() };
    }

    /// <summary>What is shown now of a sub-agent's context window, and of the plans its distribution's agents told of. Nothing is asked for: it comes by SicTerm's own reads.</summary>
    private JsonObject RigWslUsage(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        if (pane.Descriptor.Host is not { } host) throw new RigError("bad_request", "The pane is not in a distribution.");
        var plans = new JsonObject();
        foreach (var (id, reading) in _limitReadings)
            if (HostPlanSource.Parse(id) is var (of, _, plan) && of == host)
                plans[plan] = new JsonObject { ["short_percent"] = reading.Short?.UsedPercent, ["long_percent"] = reading.Long?.UsedPercent, ["read_at"] = reading.ReadAt.ToString("O") };
        return new JsonObject
        {
            ["pane_id"] = pane.Descriptor.Id, ["session_id"] = pane.Descriptor.SessionId, ["limits_shown"] = _preferences.ShowUsageLimits,
            ["context"] = pane.Context is { } context ? new JsonObject { ["used_percent"] = context.UsedPercent, ["window_tokens"] = context.WindowTokens, ["model"] = context.Model } : null,
            ["plans"] = plans
        };
    }

    /// <summary>
    /// Looks in every command line of the distribution, and of this PC, for the run's secrets (each launch's proof, each pane's token) and for
    /// <c>words</c> of the task. They are searched for from standard input there, so that the search puts them in no command line; the answer says
    /// which kind was found and never the secret itself. <c>pane_id</c>'s launch and briefs folder are public and searched for with them: only a
    /// search that finds both has read the sub-agent's own command line and its supervisor's.
    /// </summary>
    private async Task<JsonNode?> RigWslLeaksAsync(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        if (pane.Descriptor.Host is not { } host || _wslPanes.GetValueOrDefault(pane)?.Launch is not { } launch) throw new RigError("not_running", "The pane has no session in a distribution.");
        var words = (parameters["words"] as JsonArray ?? []).Select(item => item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : "").ToArray();
        if (words.Length == 0 || words.Any(word => word.Length < 6 || word.Any(char.IsControl))) throw new RigError("bad_request", "words is a list of words of the task, six characters or more each.");
        var proofs = (_wslCheckLaunches ?? []).Select(ticket => ticket.Proof).ToArray();
        var tokens = _paneTeams.Values.Select(team => team.Token).ToArray();
        if (proofs.Length == 0) throw new RigError("no_proofs", "No launch's proof was kept.");
        var brief = "briefs/" + pane.Descriptor.Id;
        string[] wanted = [launch, brief, .. proofs, .. tokens, .. words];
        // Not grep -o: of two that meet in one place it would give the first alone.
        const string script = """
            LC_ALL=C; export LC_ALL
            while IFS= read -r w; do
              n=0
              for f in /proc/[0-9]*/cmdline; do printf '%s\n' "$w" | grep -a -q -s -F -f - "$f" && { n=1; break; }; done
              printf '%s' "$n"
            done
            """;
        var result = await Task.Run(() => _wsl.ExecuteAsync(host.Name!, WslAccessReason.StartTerminal, "/bin/sh", ["-c", script.ReplaceLineEndings("\n")], RigLinuxLimit,
            input: async (stream, stop) => await stream.WriteAsync(Encoding.UTF8.GetBytes(string.Join('\n', wanted) + "\n"), stop)));
        var found = Encoding.UTF8.GetString(result.Output).Trim();
        if (found.Length != wanted.Length) throw new RigError("not_searched", "The command lines in " + host + " could not be searched.");
        bool Any(int from, int count) => found.AsSpan(from, count).Contains('1');
        var windows = await WindowsCommandLinesAsync();
        bool Here(IEnumerable<string> secrets) => secrets.Any(secret => windows.Contains(secret, StringComparison.OrdinalIgnoreCase));
        return new JsonObject
        {
            ["launch_seen"] = found[0] == '1', ["brief_seen"] = found[1] == '1', ["proofs"] = proofs.Length, ["tokens"] = tokens.Length,
            ["linux"] = new JsonObject { ["proof"] = Any(2, proofs.Length), ["token"] = Any(2 + proofs.Length, tokens.Length), ["task"] = Any(2 + proofs.Length + tokens.Length, words.Length) },
            ["windows_launch_seen"] = Here([launch]), ["windows"] = new JsonObject { ["proof"] = Here(proofs), ["token"] = Here(tokens), ["task"] = Here(words) }
        };
    }

    /// <summary>Settings' Disable, its question answered with Force stops it: a sub-agent at a prompt is given no key. Does nothing for one that is off.</summary>
    private async Task<JsonNode?> RigWslDisableAsync(HostTarget host)
    {
        if (WslHostOf(host) is not null)
        {
            foreach (var pane in AllPanes.Where(pane => pane.Descriptor.Host == host && pane.IsRunning).ToArray()) await StopWslPaneAsync(pane);
            await DisableWslAsync(host);
        }
        if (_wslErrors.GetValueOrDefault(host) is { } trouble) throw new RigError("not_disabled", trouble);
        if (WslHostOf(host) is not null) throw new RigError("not_disabled", host + " is still on.");
        _wslCheckLaunches = null;
        Diagnostics.Log("rig: " + host + " disabled");
        return RigWslState(host);
    }
}
#endif
