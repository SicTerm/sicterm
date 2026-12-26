using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Rig;

namespace Sic.RigDriver;

/// <summary>
/// The rig's <c>--wsl-teams</c> run: a lead on this PC, which the rig stands in for, and real Claude Code and Codex sub-agents in a WSL
/// distribution. The parts (<see cref="WslTeamRules.Parts"/>) run one after another, since a cut bridge is cut for all of them; one that fails
/// leaves the others to run. A quota stop is told and never tried again, and an agent's question whether to trust its folder is left to a person.
/// Whatever happens, the distribution is turned off again while SicTerm is there to do it, and what is still the run's is then taken out.
/// </summary>
internal sealed partial class RigRun
{
    private static readonly TimeSpan LinuxLimit = TimeSpan.FromSeconds(30), EnableLimit = TimeSpan.FromSeconds(120), ReplyLimit = TimeSpan.FromSeconds(120), UsageLimit = TimeSpan.FromSeconds(50);

    private readonly JsonObject _wslParts = [], _wslFacts = [];
    /// <summary>What did not hold and keeps nothing else from being tried.</summary>
    private readonly List<string> _wslWrong = [];
    private WslShell? _linux;
    private string? _wslRoot, _wslHome, _wslLead, _wslClaude;
    private bool _wslOn;

    private WslTeamOptions Wsl => options.Wsl!;
    private int PromptSeconds => options.Restarts?.PromptSeconds ?? options.Wsl?.PromptSeconds ?? 60;
    private string In(string folder) => _wslRoot + "/" + folder;

    private async Task WslTeamsAsync(RigClient client, string workspace, CancellationToken stop)
    {
        _linux = new WslShell(Wsl.Distribution);
        var clean = Wsl.Parts.SequenceEqual([WslTeamRules.Clean]);
        if (clean) await StepAsync("earlier_runs", async () =>
        {
            foreach (var folder in (await _linux.RunAsync(WslTeamRules.FindFolders, LinuxLimit, stop, Wsl.Parent ?? "")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if ((await SweepAsync(folder)).Where(line => line.StartsWith("kept ", StringComparison.Ordinal)).ToArray() is { Length: > 0 } stays) _wslWrong.Add("clean: " + string.Join("; ", stays));
            return true;
        });
        Exception? failed = null;
        try
        {
            await StepAsync("wsl_folder", async () =>
            {
                var made = (await _linux.RunAsync(WslTeamRules.MakeFolder, LinuxLimit, stop, Wsl.Parent ?? "", Guid.NewGuid().ToString("N"))).Split('\n');
                (_wslHome, _wslRoot) = (made[0], made[1]);
                return true;
            });
            // Known before it is on, so that a run stopped at any moment after this has it in its note.
            var state = await CallWslAsync(client, "wsl_state", null, CallTimeout, stop);
            if (state?["on"]?.GetValue<bool>() != false) throw new InvalidOperationException("The rig's SicTerm has the distribution on already.");
            await NoteAsync("instance=" + Str(state, "instance"), stop);
            _wslOn = true;
            var enabled = await StepAsync("wsl_enable", () => CallWslAsync(client, "wsl_enable", null, EnableLimit, stop));
            _wslFacts["agents"] = enabled?["agents"]?.DeepClone();
            if (!clean)
            {
                await StepAsync("configure_teams", () => client.CallAsync("configure_teams", new JsonObject
                {
                    ["allow_agent_teams"] = true, ["allow_profiles"] = new JsonArray("claude-ask", "codex-read-only", "codex-auto"), ["auto_approve_first_spawn"] = "auto-edit", ["spawn_answer"] = "allow"
                }, CallTimeout, stop));
                _wslLead = Str(await StepAsync("open_lead", () => client.CallAsync("open_lead", new JsonObject { ["folder"] = workspace }, OpenTimeout, stop)), "pane_id")
                    ?? throw new InvalidOperationException("open_lead returned no pane_id.");
                await PartsAsync(client, stop);
            }
        }
        // Kept until the distribution is off again: that is done here, whatever this was.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failed = exception;
            await CaptureScreensAsync(client);
        }
        if (_wslOn)
        {
            // Not by the run's clock, which may be what ran out.
            using var late = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await StepAsync("wsl_disable", () => CallWslAsync(client, "wsl_disable", null, TimeSpan.FromSeconds(80), late.Token)); }
            catch (Exception exception) when (failed is not null && exception is not OutOfMemoryException) { }
        }
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        if (_wslWrong.Count > 0) throw new InvalidOperationException(string.Join(" ", _wslWrong));
    }

    private Task<JsonNode?> CallWslAsync(RigClient client, string method, JsonObject? parameters, TimeSpan limit, CancellationToken stop)
    {
        parameters ??= [];
        parameters["distribution"] = Wsl.Distribution;
        return client.CallAsync(method, parameters, limit, stop);
    }

    private Task NoteAsync(string line, CancellationToken stop) => _linux!.RunAsync(WslTeamRules.AddNote, LinuxLimit, stop, _wslRoot!, line);

    private async Task PartsAsync(RigClient client, CancellationToken stop)
    {
        RunStop? stopped = null;
        foreach (var part in Wsl.Parts)
        {
            if (part == WslTeamRules.Bridge && _wslClaude is null) { _wslParts[part] = "not run: there is no Claude Code sub-agent"; continue; }
            var (before, bad) = (_wslWrong.Count, true);
            Task run = part switch
            {
                WslTeamRules.Refusals => RefusalsAsync(client, stop), WslTeamRules.Claude => ClaudeAsync(client, stop), WslTeamRules.Bridge => BridgeAsync(client, stop), _ => CodexAsync(client, stop)
            };
            try
            {
                await run;
                bad = _wslWrong.Count > before;
                _wslParts[part] = bad ? RigRules.Fail : RigRules.Pass;
            }
            catch (RunStop early)
            {
                _wslParts[part] = early.Status + ": " + early.Message;
                stopped ??= early;
            }
            catch (Exception exception) when (exception is InvalidOperationException or RigCallException { Code: not ("closed" or "closing") } or TimeoutException && !stop.IsCancellationRequested)
            {
                _wslParts[part] = RigRules.Fail + ": " + exception.Message;
                _wslWrong.Add(part + ": " + exception.Message);
            }
            // As it stood, while it is there. Its sub-agent is not closed by a typed exit, whose Enter could answer a question; Disable ends it.
            if (bad)
            {
                await CaptureScreensAsync(client);
                foreach (var (name, text) in _captures.ToArray())
                    if (name.StartsWith("failure:", StringComparison.Ordinal)) { _captures.Remove(name); _captures[part + ":" + name["failure:".Length..]] = text?.DeepClone(); }
            }
            // One claude part leaves its sub-agent for the bridge part.
            if (part == WslTeamRules.Claude && _wslClaude is { } idle && !Wsl.Parts.Contains(WslTeamRules.Bridge)) { _wslClaude = null; await CloseChildAsync(client, idle, "claude", stop); }
        }
        // A failure is what the run ends with, before a stop that is nobody's fault.
        if (_wslWrong.Count == 0 && stopped is not null) throw stopped;
    }

    // ---- refusals ----

    /// <summary>Starts that have to be refused, each for its own reason, and nothing of them left: no pane, brief, worktree or branch. No model is asked.</summary>
    private async Task RefusalsAsync(RigClient client, CancellationToken stop)
    {
        await _linux!.RunAsync(WslTeamRules.MakeRepositories, LinuxLimit, stop, _wslRoot!);
        var before = await _linux.RunAsync(WslTeamRules.ListWork, LinuxLimit, stop, _wslRoot!);
        foreach (var (name, added, profile, folder, worktree, code, says) in new[]
        {
            ("not_added", In("claude"), "claude-ask", In("outside"), false, "folder_not_allowed", (string[])[]),
            ("home", _wslHome!, "claude-ask", _wslHome!, false, "folder_not_allowed", ["briefs"]),
            ("codex_write_home", _wslHome!, "codex-auto", _wslHome!, false, "folder_not_allowed", ["holds SicTerm's own", _wslHome! + "/.local/state/sicterm"]),
            ("sandbox_mode", In("pinned"), "codex-read-only", In("pinned"), false, "tool_unsupported", ["sandbox_mode in " + In("pinned/.codex/config.toml")]),
            ("sandbox_mode_worktree", In("pinned"), "codex-read-only", In("pinned"), true, "tool_unsupported", ["sandbox_mode in ", "/.codex/config.toml"]),
            ("uncommitted_worktree", In("repo"), "claude-ask", In("repo/new"), true, "folder_not_allowed", ["last commit", In("repo/new")])
        })
        {
            await StepAsync("refused:" + name, async () =>
            {
                await FoldersAsync(client, stop, added);
                string? told = null;
                try
                {
                    var started = await SpawnAsync(client, profile, folder, "Reply with the word no.", stop, worktree);
                    // Left for Disable to end: it may be asking about its folder already, and a typed exit's Enter would answer that.
                    _wslWrong.Add("refusals: " + name + " started a sub-agent.");
                    if (Str(started, "pane_id") is { } id) await NoteAsync("pane=" + id, stop);
                }
                catch (RigCallException refused)
                {
                    told = refused.Code + ": " + refused.Reason;
                    if (refused.Code != code || !says.All(part => refused.Reason.Contains(part, StringComparison.Ordinal))) _wslWrong.Add("refusals: " + name + " was refused in other words: " + told);
                }
                _wslFacts["refused:" + name] = told;
                return true;
            });
        }
        await StepAsync("nothing_left", async () =>
        {
            var after = "";
            // A worktree of a refused start may still be on its way out.
            for (var at = 0; at < 8; at++)
            {
                after = await _linux.RunAsync(WslTeamRules.ListWork, LinuxLimit, stop, _wslRoot!);
                if (after == before) break;
                await Task.Delay(1000, stop);
            }
            if (after != before) _wslWrong.Add("refusals: something was left: " + string.Join("; ", after.Split('\n').Except(before.Split('\n'))));
            if ((await ChildrenAsync(client, stop)).Count > 0) _wslWrong.Add("refusals: a pane was left.");
            return true;
        });
    }

    // ---- agents ----

    private async Task ClaudeAsync(RigClient client, CancellationToken stop)
    {
        await FoldersAsync(client, stop, In("claude"));
        var (pane, id, words) = await FirstTurnAsync(client, "claude", "claude-ask", In("claude"), stop);
        await LooksAsync(client, "claude", id, words, "claude", stop);
        await SendAsync(client, "claude:send", pane, id, stop);
        _wslClaude = pane + "\n" + id;
    }

    private async Task CodexAsync(RigClient client, CancellationToken stop)
    {
        await FoldersAsync(client, stop, In("codex"));
        var (pane, id, words) = await FirstTurnAsync(client, "codex_read_only", "codex-read-only", In("codex"), stop);
        // Codex is given no session: its pane has one only once the transcript was found by the brief its session began with.
        await StepAsync("codex_transcript", async () =>
        {
            await WaitForAsync("Codex's transcript to be found by its brief", TimeSpan.FromSeconds(20), async due => (await ChildrenAsync(client, due)).Any(item => Str(item, "pane_id") == id && Str(item, "session_id") is { Length: > 0 }), stop);
            return true;
        });
        await LooksAsync(client, "codex", id, words, "chatgpt", stop);
        await SendAsync(client, "codex_read_only:send", pane, id, stop);
        await CloseChildAsync(client, pane + "\n" + id, "codex_read_only", stop);

        var (first, second, whole) = WslTeamRules.NewWord();
        var file = "made-" + first + ".txt";
        var (writer, writerId) = await StartAsync(client, "codex_auto_edit", "codex-auto", In("codex"),
            WslTeamRules.Write(first, second, file), stop);
        await ReplyAsync(client, "codex_auto_edit:reply", writer.Pane, writer.Turn, writerId, whole, stop);
        await StepAsync("codex_auto_edit:file", async () =>
        {
            var held = await _linux!.RunAsync("cat -- \"$1\"", LinuxLimit, stop, In("codex/" + file));
            if (held.Trim() != whole) throw new InvalidOperationException("The file holds something else than the word.");
            return true;
        });
        await CloseChildAsync(client, writer.Pane + "\n" + writerId, "codex_auto_edit", stop);
    }

    private async Task<(string Pane, string Id, string[] Words)> FirstTurnAsync(RigClient client, string name, string profile, string folder, CancellationToken stop)
    {
        var (first, second, whole) = WslTeamRules.NewWord();
        var (started, id) = await StartAsync(client, name, profile, folder, WslTeamRules.Join(first, second), stop);
        await ReplyAsync(client, name + ":reply", started.Pane, started.Turn, id, whole, stop);
        return (started.Pane, id, [first, second]);
    }

    private async Task<((string Pane, string Turn) Started, string Id)> StartAsync(RigClient client, string name, string profile, string folder, string task, CancellationToken stop) =>
        await StepAsync(name + ":start", async () =>
        {
            var started = await SpawnAsync(client, profile, folder, task, stop);
            var id = Str(started, "pane_id") ?? throw new InvalidOperationException("The start named no pane.");
            await NoteAsync("pane=" + id, stop);
            _wslFacts[name] = new JsonObject { ["profile"] = Str(started, "profile"), ["model"] = Str(started, "model"), ["pane_id"] = id };
            return ((Str(started, "pane")!, Str(started, "turn")!), id);
        });

    private async Task SendAsync(RigClient client, string name, string pane, string id, CancellationToken stop)
    {
        var (first, second, whole) = WslTeamRules.NewWord();
        var turn = await StepAsync(name, () => MessageAsync(client, pane, WslTeamRules.Join(first, second), stop));
        await ReplyAsync(client, name + ":reply", pane, turn, id, whole, stop);
    }

    /// <summary>What can be seen of a sub-agent at rest: that no command line has the task or a secret, and that its context and its plan are shown.</summary>
    private async Task LooksAsync(RigClient client, string name, string id, string[] words, string plan, CancellationToken stop)
    {
        var leaks = await StepAsync(name + ":command_lines", () => client.CallAsync("wsl_leaks", new JsonObject { ["pane_id"] = id, ["words"] = new JsonArray([.. words.Select(word => (JsonNode?)JsonValue.Create(word))]) }, TimeSpan.FromSeconds(45), stop));
        _wslFacts[name + ":command_lines"] = leaks?.DeepClone();
        foreach (var read in new[] { "launch_seen", "brief_seen", "windows_launch_seen" })
            if (leaks?[read]?.GetValue<bool>() != true) _wslWrong.Add(name + ": the command lines were not read (" + read + "), so nothing is known of them.");
        foreach (var where in new[] { "linux", "windows" })
            foreach (var kind in new[] { "proof", "token", "task" })
                if (leaks?[where]?[kind]?.GetValue<bool>() != false) _wslWrong.Add(name + ": a command line in " + where + " holds the " + kind + ".");
        await StepAsync(name + ":usage", async () =>
        {
            JsonNode? shown = null;
            var there = await RigDriverRules.PollAsync(UsageLimit, TimeSpan.FromSeconds(1), async due =>
            {
                shown = await client.CallAsync("wsl_usage", new JsonObject { ["pane_id"] = id }, CallTimeout, due);
                return shown?["context"]?["used_percent"] is not null && shown["plans"]?[plan] is not null;
            }, stop);
            _wslFacts[name + ":usage"] = shown?.DeepClone();
            if (!there) _wslWrong.Add(name + ": its context or its plan was not shown within " + UsageLimit.TotalSeconds + " seconds.");
            return true;
        });
    }

    // ---- the bridge ----

    private async Task BridgeAsync(RigClient client, CancellationToken stop)
    {
        var (pane, id) = _wslClaude!.Split('\n') is [var named, var known] ? (named, known) : throw new InvalidOperationException("No sub-agent.");

        var cut = WslTeamRules.NewWord();
        var turn = await StepAsync("bridge:send", () => MessageAsync(client, pane, WslTeamRules.Long(cut.First, cut.Second), stop));
        await CutAsync(client, "bridge:cut", id, cut.Whole, stop);
        await FinishedAsync(client, "bridge:finished_without_it", id, cut.Whole, stop);
        await StepAsync("bridge:still_open", async () =>
        {
            var answer = await WaitOnceAsync(client, pane, turn, 2, stop);
            if (Str(answer, "status") != "still_working") _wslWrong.Add("bridge: a turn was " + Str(answer, "status") + " while nothing of it could be read.");
            return true;
        });
        await ReconnectAsync(client, "bridge:back", stop);
        await ReplyAsync(client, "bridge:reply", pane, turn, id, cut.Whole, stop);

        var (asked, own) = (WslTeamRules.NewWord(), WslTeamRules.NewWord());
        turn = await StepAsync("takeover:send", () => MessageAsync(client, pane, WslTeamRules.Long(asked.First, asked.Second), stop));
        await StepAsync("takeover:typed", async () =>
        {
            await client.CallAsync("send_input", new JsonObject { ["pane_id"] = id, ["text"] = WslTeamRules.Join(own.First, own.Second), ["enter"] = true }, CallTimeout, stop);
            await WaitForAsync("the takeover", TimeSpan.FromSeconds(5), async due => (await ChildrenAsync(client, due)).Any(item => Str(item, "pane_id") == id && Str(item, "control") == "user"), stop);
            return true;
        });
        await CutAsync(client, "takeover:cut", id, own.Whole, stop);
        await FinishedAsync(client, "takeover:finished_without_it", id, own.Whole, stop);
        await StepAsync("takeover:hand_back", () => client.CallAsync("set_control", new JsonObject { ["pane_id"] = id, ["to"] = "lead" }, CallTimeout, stop));
        await ReconnectAsync(client, "takeover:back", stop);
        var handed = await ReplyAsync(client, "takeover:reply", pane, turn, id, own.Whole, stop);
        _wslFacts["takeover"] = Str(handed, "takeover");
        if (Str(handed, "takeover") != "user_redirected" || handed?["user_messages"]?.ToJsonString().Contains(own.First, StringComparison.Ordinal) != true)
            _wslWrong.Add("bridge: the reply after the hand-back does not say what the user had sent (" + (Str(handed, "takeover") ?? "no takeover") + ").");
        await CloseChildAsync(client, _wslClaude!, "claude", stop);
    }

    /// <summary>Ends the bridge's process there. A cut that comes after the reply shows nothing, so the reply must not be on the screen yet.</summary>
    private async Task CutAsync(RigClient client, string name, string id, string whole, CancellationToken stop) => await StepAsync(name, async () =>
    {
        var state = await CallWslAsync(client, "wsl_state", null, CallTimeout, stop);
        await _linux!.RunAsync(WslTeamRules.CutBridge, LinuxLimit, stop, Str(state, "instance")!);
        var screen = await ScreenAsync(client, id, stop);
        await WaitForAsync("the loss of the bridge", TimeSpan.FromSeconds(10), async due => Str(await CallWslAsync(client, "wsl_state", null, CallTimeout, due), "bridge") == "Disconnected", stop);
        if (WslTeamRules.Shows(screen, whole)) throw new InvalidOperationException("The sub-agent had finished before the bridge was cut, so this showed nothing. Running the part again may do.");
        return true;
    });

    /// <summary>The reply is on the sub-agent's screen, whose terminal needs no bridge, and its Stop hook has had time to run and find nobody.</summary>
    private async Task FinishedAsync(RigClient client, string name, string id, string whole, CancellationToken stop) => await StepAsync(name, async () =>
    {
        await WaitForAsync("the reply on the sub-agent's screen", ReplyLimit, async due => WslTeamRules.Shows(await ScreenAsync(client, id, due), whole), stop);
        await Task.Delay(TimeSpan.FromSeconds(5), stop);
        if (Str(await CallWslAsync(client, "wsl_state", null, CallTimeout, stop), "bridge") != "Disconnected") throw new InvalidOperationException("The bridge came back by itself, so this showed nothing.");
        return true;
    });

    private async Task ReconnectAsync(RigClient client, string name, CancellationToken stop) => await StepAsync(name, async () =>
    {
        var state = await CallWslAsync(client, "wsl_reconnect", null, TimeSpan.FromSeconds(60), stop);
        return Str(state, "bridge") == "Ready" ? true : throw new InvalidOperationException("The bridge is " + Str(state, "bridge") + " after Reconnect.");
    });

    // ---- a lead's calls ----

    /// <summary>By the rig's stand-in, or by a real lead's own way to SicTerm where the run has one (RejoinRun.cs).</summary>
    private Task<JsonNode?> LeadAsync(RigClient client, string method, JsonObject parameters, TimeSpan limit, CancellationToken stop) =>
        _leads.Count > 0 ? RealLeadAsync(client, method, parameters, stop) : client.CallAsync("team_call", new JsonObject { ["pane_id"] = _wslLead, ["method"] = method, ["params"] = parameters }, limit, stop);

    private Task FoldersAsync(RigClient client, CancellationToken stop, params string[] folders) =>
        CallWslAsync(client, "wsl_folders", new JsonObject { ["folders"] = new JsonArray([.. folders.Select(folder => (JsonNode?)JsonValue.Create(folder))]) }, CallTimeout, stop);

    /// <summary>At low effort: the tasks need none.</summary>
    private Task<JsonNode?> SpawnAsync(RigClient client, string profile, string folder, string task, CancellationToken stop, bool worktree = false) => LeadAsync(client, "spawn", new JsonObject
    {
        ["role"] = "Check", ["task"] = task, ["summary"] = "check", ["profile"] = profile, ["host"] = "wsl:" + Wsl.Distribution, ["folder"] = folder, ["worktree"] = worktree, ["effort"] = "low"
    }, OpenTimeout, stop);

    private async Task<string> MessageAsync(RigClient client, string pane, string message, CancellationToken stop) =>
        Str(await LeadAsync(client, "send", new JsonObject { ["pane"] = pane, ["message"] = message }, TimeSpan.FromSeconds(60), stop), "turn") ?? throw new InvalidOperationException("The message has no turn.");

    /// <summary>Short waits, one after another: the rig answers one call at a time, and the sub-agent's screen is looked at between them.</summary>
    private Task<JsonNode?> WaitOnceAsync(RigClient client, string pane, string turn, int seconds, CancellationToken stop) =>
        LeadAsync(client, "wait", new JsonObject { ["pane"] = pane, ["turn"] = turn, ["timeout_sec"] = seconds }, CallTimeout, stop);

    /// <summary>
    /// The turn's reply, which must hold <paramref name="whole"/>. Any question of the agent's ends the part but the one about its folder, which waits
    /// for a person at SicTerm's window. An answer typed there may count as the user's takeover, and is then handed back.
    /// </summary>
    private async Task<JsonNode?> ReplyAsync(RigClient client, string name, string pane, string turn, string id, string whole, CancellationToken stop) => await StepAsync(name, async () =>
    {
        var (deadline, askedAt, seenAt) = (DateTime.UtcNow + ReplyLimit, (DateTime?)null, DateTime.MinValue);
        while (DateTime.UtcNow < deadline)
        {
            var answer = await WaitOnceAsync(client, pane, turn, 3, stop);
            switch (Str(answer, "status"))
            {
                case "done":
                    if (Str(answer, "reply")?.Contains(whole, StringComparison.Ordinal) != true) throw new InvalidOperationException("The reply is another one: " + Str(answer, "reply"));
                    return answer;
                case "quota": throw new RunStop(RigRules.Quota, "The sub-agent stopped at its usage limit" + (Str(answer, "resets_at") is { } at ? " until " + at : "") + ".");
                case "still_working" or "blocked" or "taken_over": break;
                default: throw new InvalidOperationException("The turn ended without the reply: " + answer?.ToJsonString());
            }
            if (WslTeamRules.AsksForTrust(await ScreenAsync(client, id, stop)))
            {
                if (askedAt is null)
                {
                    askedAt = DateTime.UtcNow;
                    Record("trust_question", true, 0, name);
                    Console.Error.WriteLine($"WAITING {PromptSeconds} s: a sub-agent asks whether to trust a folder of the run's. It is answered in SicTerm's window, by a person.");
                }
                if (DateTime.UtcNow - askedAt > TimeSpan.FromSeconds(PromptSeconds)) throw new RunStop(RigRules.Blocked, "The sub-agent asks whether to trust its folder, and nobody answered.");
                seenAt = DateTime.UtcNow;
                deadline = seenAt + ReplyLimit;
                continue;
            }
            if (Str(answer, "status") == "taken_over")
            {
                if (askedAt is null) throw new InvalidOperationException("The sub-agent is the user's, though nobody had anything to answer.");
                await client.CallAsync("set_control", new JsonObject { ["pane_id"] = id, ["to"] = "lead" }, CallTimeout, stop);
            }
            // A moment after the answer, SicTerm may not have seen yet that the question is gone.
            else if (Str(answer, "status") == "blocked" && DateTime.UtcNow - seenAt > TimeSpan.FromSeconds(10)) throw new RunStop(RigRules.Blocked, "The sub-agent waits on a question of its own (its screen is in the result).");
        }
        throw new TimeoutException("No reply within " + ReplyLimit.TotalSeconds + " seconds.");
    });

    private async Task CloseChildAsync(RigClient client, string child, string name, CancellationToken stop) => await StepAsync(name + ":close", async () =>
    {
        var closed = await LeadAsync(client, "close", new JsonObject { ["pane"] = child.Split('\n')[0] }, OpenTimeout, stop);
        return closed?["closed"]?.GetValue<bool>() == true ? true : throw new InvalidOperationException("The sub-agent's pane stayed.");
    });

    private async Task<string?> ScreenAsync(RigClient client, string id, CancellationToken stop)
    {
        try { return Str(await client.CallAsync("read_screen", new JsonObject { ["pane_id"] = id }, CallTimeout, stop), "text"); }
        catch (RigCallException gone) when (gone.Code == "not_running") { return null; }
    }

    private async Task<List<JsonObject>> ChildrenAsync(RigClient client, CancellationToken stop) =>
        [.. (await client.CallAsync("list_panes", null, CallTimeout, stop) as JsonArray ?? []).OfType<JsonObject>().Where(item => Str(item, "lead_id") == _wslLead)];

    // ---- what is left ----

    /// <summary>
    /// Once SicTerm and all it started here have ended: what is the run's still is told and taken out. After a pass nothing may be there but the briefs
    /// of its closed sub-agents, which SicTerm keeps for a while.
    /// </summary>
    private async Task WslSweepAsync()
    {
        if (_wslRoot is null) return;
        try
        {
            var left = await SweepAsync(_wslRoot);
            if (left.Where(line => !line.StartsWith("brief ", StringComparison.Ordinal) && !line.StartsWith("removed ", StringComparison.Ordinal)).ToArray() is { Length: > 0 } wrong)
                Fail(RigRules.Fail, "Left in the distribution after Disable: " + string.Join("; ", wrong));
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException or System.ComponentModel.Win32Exception)
        {
            Record("sweep", false, 0, exception.Message);
            Fail(RigRules.Fail, "The run's folder in the distribution may still be there: " + _wslRoot + ". " + exception.Message);
        }
    }

    private async Task<string[]> SweepAsync(string folder)
    {
        var at = _clock.ElapsedMilliseconds;
        var left = (await _linux!.RunAsync(WslTeamRules.Sweep, TimeSpan.FromSeconds(45), CancellationToken.None, folder)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Record("sweep", true, _clock.ElapsedMilliseconds - at, string.Join("; ", left));
        return left;
    }

    private JsonObject WslResult() => new()
    {
        ["distribution"] = Wsl.Distribution, ["folder"] = _wslRoot, ["parts"] = _wslParts, ["wrong"] = new JsonArray([.. _wslWrong.Select(line => (JsonNode?)JsonValue.Create(line))]), ["facts"] = _wslFacts
    };
}
