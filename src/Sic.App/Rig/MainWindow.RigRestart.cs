#if SICTERM_TEST_RIG
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// The test rig's calls for a run that ends SicTerm and starts it again on the same data folder (tests\Sic.RigDriver, <c>--restarts</c>):
/// <c>set_profile</c>, <c>resume_pane</c> and <c>exit_pane</c>, and, where the lead is a real agent, <c>set_agent</c>, <c>set_direct</c>, <c>click_held</c>, <c>hide</c>,
/// <c>team_state</c>, <c>team_cli</c> and <c>open_saved</c>. Each does what its button does, by the same method.
/// </summary>
internal sealed partial class MainWindow
{
    private Task<JsonNode?>? RigRestartCall(string? method, JsonObject parameters) => method switch
    {
        "set_profile" => RigOnUi(() => Task.FromResult<JsonNode?>(RigSetProfile(parameters))),
        "resume_pane" => RigOnUi(() => RigResumePaneAsync(parameters)),
        "exit_pane" => RigOnUi(() => RigExitPaneAsync(parameters)),
        "set_agent" => RigOnUi(() => Task.FromResult<JsonNode?>(RigSetAgent(parameters))),
        "set_direct" => RigOnUi(() => Task.FromResult<JsonNode?>(RigSetDirect(parameters))),
        "click_held" => RigOnUi(() => { RigPane(parameters).ClickHeld(); return Task.FromResult<JsonNode?>(new JsonObject()); }),
        // As its tray icon does: the window goes, and its panes and its pipe stay.
        "hide" => RigOnUi(() => { AppWindow.Hide(); return Task.FromResult<JsonNode?>(new JsonObject { ["visible"] = AppWindow.IsVisible }); }),
        "team_state" => RigOnUi(() => Task.FromResult<JsonNode?>(RigTeamState(parameters))),
        // Off the UI thread, which has to answer what it asks.
        "team_cli" => RigTeamCliAsync(parameters),
        "open_saved" => RigOnUi(() => RigOpenSavedAsync(parameters)),
        _ => null
    };

    private const string RigProfilePrefix = "check-";

    /// <summary>The custom profiles the consent question's answer allows with the ceiling: the run's own.</summary>
    private IEnumerable<string> RigTicks() => Profiles.Select(profile => profile.Id).Where(id => id.StartsWith(RigProfilePrefix, StringComparison.Ordinal));

    /// <summary>
    /// A profile of the run's own in Settings, which agents may start: made, or changed to other <c>arguments</c>, or deleted when there are none.
    /// Its <c>tool</c>'s agent is this PC's, or that of a <c>distribution</c>. Never a profile SicTerm comes with, which is back with its own options as soon as it is deleted. In memory, in the run's own settings.
    /// </summary>
    private JsonObject RigSetProfile(JsonObject parameters)
    {
        var id = Text(parameters, "id");
        if (id is null || !id.StartsWith(RigProfilePrefix, StringComparison.Ordinal) || !TeamProfiles.IsWellFormedId(id)) throw new RigError("bad_request", "id is a profile's of the run, check- and a name.");
        var others = Profiles.Where(profile => profile.Id != id).ToList();
        if (parameters["arguments"] is { } given)
        {
            if (given is not JsonArray list || list.Any(item => item?.GetValueKind() != JsonValueKind.String)) throw new RigError("bad_request", "arguments is a list of options.");
            var host = parameters["distribution"] is null ? HostTarget.Local : RigHost(parameters);
            var agent = _preferences.Agents.FirstOrDefault(item => item.ToolId == Text(parameters, "tool") && item.RunsOn == host) ?? throw new RigError("unknown_agent", "tool is an agent's on " + host + ".");
            others.Add(new TeamProfile(id, "Check", agent.Id, [.. list.Select(item => item!.GetValue<string>())],
                Text(parameters, "mode") ?? "Check", true));
        }
        _preferences.TeamProfiles = others;
        RefreshSettingsSummaries();
        var now = Profiles.FirstOrDefault(profile => profile.Id == id);
        Diagnostics.Log("rig: profile " + id + (now is null ? " deleted" : " set"));
        return new JsonObject { ["id"] = id, ["there"] = now is not null, ["arguments"] = now is null ? null : new JsonArray([.. now.Arguments.Select(item => (JsonNode?)JsonValue.Create(item))]) };
    }

    /// <summary>
    /// The pane's Resume. What it would have shown as a notice, and the refusal it shows on the pane, are in the answer. With <c>unseen</c> the pane is
    /// in a tab of its own by then, behind another, as after a restart one is that the user has not looked at yet: its terminal gets no page.
    /// </summary>
    private async Task<JsonNode?> RigResumePaneAsync(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        var said = new JsonArray();
        if (parameters["unseen"]?.GetValueKind() == JsonValueKind.True)
        {
            MovePaneToNewTab(pane);
            if (_open.Values.FirstOrDefault(host => !ReferenceEquals(host, HostOf(pane))) is not { } other) throw new RigError("no_other_tab", "There is no other tab to show.");
            ShowHost(other);
        }
        var runs = await ResumePaneAsync(pane, new StartRequest("the rig", DateTimeOffset.UtcNow), text => said.Add((JsonNode?)JsonValue.Create(text)));
        return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["is_running"] = runs, ["session_id"] = pane.Descriptor.SessionId, ["refused"] = pane.LimitsRefused, ["said"] = said, ["unseen"] = pane.Terminal is { Headless: true } };
    }

    private static readonly TimeSpan RigRestLimit = TimeSpan.FromSeconds(40), RigQuiet = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Asks the pane's agent to exit, as closing the pane cleanly does, once nothing has come from it for a moment. The answer says whether it ended by
    /// itself or its supervisor ended it, and whether its tab was never shown until then. With <c>shown</c> it is asked at once, also at work, its tab shown or not.
    /// </summary>
    private async Task<JsonNode?> RigExitPaneAsync(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        if (pane.Terminal is not { IsRunning: true } terminal) throw new RigError("not_running", "The pane is not running.");
        if (parameters["shown"]?.GetValueKind() == JsonValueKind.True)
        {
            await pane.TryExitAsync(ExitBudget);
            return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["is_running"] = pane.IsRunning, ["by_itself"] = pane.ExitedOnRequest, ["by_the_distribution"] = pane.EndedByHost };
        }
        if (!terminal.Headless) throw new RigError("shown", "The pane's tab was shown; without shown, exit_pane is for one that was not.");
        var (waited, still, held) = (System.Diagnostics.Stopwatch.StartNew(), System.Diagnostics.Stopwatch.StartNew(), 0L);
        while (waited.Elapsed < RigRestLimit && (held == 0 || still.Elapsed < RigQuiet))
        {
            await Task.Delay(200);
            if (terminal.HeadlessHeld == held) continue;
            held = terminal.HeadlessHeld;
            still.Restart();
        }
        await pane.TryExitAsync(ExitBudget);
        return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["is_running"] = pane.IsRunning, ["by_itself"] = pane.ExitedOnRequest, ["by_the_distribution"] = pane.EndedByHost, ["unseen"] = terminal.Headless, ["drawn"] = held };
    }

    // ---- a real lead and its sub-agents ----

    /// <summary>The options Settings gives one of this PC's agents, for what starts from here on. In memory, in the run's own settings; the answer has those of before.</summary>
    private JsonObject RigSetAgent(JsonObject parameters)
    {
        var agent = WindowsAgents.FirstOrDefault(item => item.Id == Text(parameters, "agent")) ?? throw new RigError("unknown_agent", "agent is an agent's id in Settings → Agents.");
        if (parameters["arguments"] is not JsonArray list || list.Any(item => item?.GetValueKind() != JsonValueKind.String)) throw new RigError("bad_request", "arguments is a list of options.");
        var before = new JsonArray([.. agent.Arguments.Select(item => (JsonNode?)JsonValue.Create(item))]);
        _preferences.Agents = [.. _preferences.Agents.Select(item => ReferenceEquals(item, agent) ? item with { Arguments = [.. list.Select(option => option!.GetValue<string>())] } : item)];
        return new JsonObject { ["agent"] = agent.Id, ["before"] = before };
    }

    /// <summary>Direct in a lead's header, turned on or off, and with <c>auto_wake</c> Settings' Auto-Wake.</summary>
    private JsonObject RigSetDirect(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { Equipped: true, LeadId: null } team) throw new RigError("not_equipped", "The pane was not started with SicTerm's tools.");
        if (parameters["auto_wake"] is JsonValue wake)
        {
            _preferences.TeamAutoWake = wake.GetValue<bool>();
            WakeSwitchesChanged();
        }
        var before = team.DirectOn;
        if (parameters["on"]?.GetValue<bool>() is { } on && on != before) pane.ClickDirect();
        return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["before"] = before, ["direct"] = team.DirectOn };
    }

    /// <summary>What SicTerm has of a pane's part in a team: for a sub-agent whether it is joined to its lead again, or why not, and each turn; for a lead its Direct.</summary>
    private JsonObject RigTeamState(JsonObject parameters)
    {
        var pane = RigPane(parameters);
        var id = pane.Descriptor.Id;
        var team = _paneTeams.GetValueOrDefault(id);
        var pending = team?.Turns?.PendingTurns.Select(item => item.Turn.Id).ToHashSet(StringComparer.Ordinal) ?? [];
        return new JsonObject
        {
            ["pane_id"] = id, ["pane"] = TeamPaneName(id), ["is_running"] = pane.IsRunning, ["lead_id"] = team?.LeadId, ["joined"] = team is { Joined: not null, LeadId: not null },
            ["record"] = pane.Descriptor.Team is not null, ["not_joined"] = team is null && pane.Descriptor.Team is not null ? NotJoinedReason(id) : null, ["direct"] = team is { Equipped: true, DirectOn: true },
            ["equipped"] = team?.Equipped == true, ["session_id"] = pane.Descriptor.SessionId, ["conversation"] = team?.Carrier?.Conversation ?? team?.Conversation.SessionId ?? pane.Descriptor.SessionId, ["presence"] = pane.PresenceState.ToString().ToLowerInvariant(),
            ["state"] = team?.Turns?.State.ToString().ToLowerInvariant(), ["control"] = team?.Turns?.Control.ToString().ToLowerInvariant(), ["held"] = team?.Turns?.ReadHeld == true,
            ["hook"] = team?.Hooks?.Current is { } hook ? hook.Report.Hook + (hook.Released ? " released" : "") : null,
            ["carrier"] = team?.CarrierHold?.Reason,
            ["wake_held"] = team?.HeldShown is { } results ? new JsonObject { ["text"] = results.Text, ["button"] = results.Button, ["pane_button"] = results.PaneButton, ["reason"] = results.Reason, ["results"] = results.Results } : null,
            ["turns"] = new JsonArray([.. (team?.Turns?.Turns ?? []).Select(turn => (JsonNode?)new JsonObject
            {
                ["id"] = turn.Id, ["status"] = turn.Status.ToString().ToLowerInvariant(), ["ended_by"] = turn.EndedBy, ["restored"] = turn.Restored, ["pending"] = pending.Contains(turn.Id)
            })])
        };
    }

    private static readonly TimeSpan RigCliLimit = TimeSpan.FromSeconds(100);

    /// <summary>
    /// A command of a real lead's: sic.exe as its agent would run it in its pane, with that pane's own place at SicTerm's control pipe. The answer has
    /// what it wrote and its exit code; the pane's token stays here.
    /// </summary>
    private async Task<JsonNode?> RigTeamCliAsync(JsonObject parameters)
    {
        if (parameters["arguments"] is not JsonArray { Count: > 0 and <= 32 } list || list.Any(item => item?.GetValueKind() != JsonValueKind.String)) throw new RigError("bad_request", "arguments is a list of up to 32 words for sic.exe.");
        var environment = new Dictionary<string, string?>();
        await RigOnUi(() =>
        {
            var pane = RigPane(parameters);
            if (_paneTeams.GetValueOrDefault(pane.Descriptor.Id) is not { Equipped: true, LeadId: null } team || !pane.IsRunning) throw new RigError("not_equipped", "The pane has no agent with SicTerm's tools.");
            environment = TeamEnvironment(pane.Descriptor.Id, team.Token);
            return Task.FromResult<JsonNode?>(null);
        });
        var start = new System.Diagnostics.ProcessStartInfo(CliPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8, WorkingDirectory = _options.DataDirectory
        };
        foreach (var item in list) start.ArgumentList.Add(item!.GetValue<string>());
        foreach (var (name, value) in environment) start.Environment[name] = value;
        using var process = System.Diagnostics.Process.Start(start) ?? throw new RigError("not_started", "sic.exe did not start.");
        process.StandardInput.Close();
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        using var limit = new CancellationTokenSource(RigCliLimit);
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new RigError("no_answer", "sic.exe did not end within " + RigCliLimit.TotalSeconds + " seconds.");
        }
        var text = await output.ConfigureAwait(false);
        JsonNode? answer = null;
        try { answer = JsonNode.Parse(text); } catch (JsonException) { }
        return new JsonObject { ["exit"] = process.ExitCode, ["answer"] = answer, ["text"] = answer is null ? text : null, ["error"] = await error.ConfigureAwait(false) };
    }

    /// <summary>Opens a conversation from Sessions, as a click on it does: <c>agent</c> and <c>session_id</c>, once the history read has it. Nothing is started.</summary>
    private async Task<JsonNode?> RigOpenSavedAsync(JsonObject parameters)
    {
        var key = Sic.Core.Appearance.TabLabels.Key(Text(parameters, "agent") ?? "", Text(parameters, "session_id") ?? "");
        for (var tries = 0; tries < 3; tries++)
        {
            await RefreshHistoryAsync(asked: true);
            if (_catalog.GetHeader(key) is not { } conversation) { await Task.Delay(1000); continue; }
            var pane = await OpenConversationAsync(conversation) ?? throw new RigError("not_opened", "The conversation did not open.");
            return new JsonObject { ["pane_id"] = pane.Descriptor.Id, ["is_running"] = pane.IsRunning, ["folder"] = pane.Descriptor.WorkingDirectory };
        }
        throw new RigError("no_conversation", "Sessions has no conversation " + key + ".");
    }
}
#endif
