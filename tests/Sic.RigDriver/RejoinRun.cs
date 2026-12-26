using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Rig;

namespace Sic.RigDriver;

/// <summary>
/// The <c>--restarts</c> run with <c>--restart-check joined</c>: a real lead, Claude Code or Codex on this PC, whose sub-agents of the same kind run
/// here and in a WSL distribution, and are its again after every way they can be parted. Before each of them every sub-agent has a reply its lead has
/// not collected, and is at work on another request:
/// <list type="number">
/// <item>SicTerm quits. The lead is resumed first, then the sub-agents;</item>
/// <item>SicTerm is ended hard, its own process alone. The sub-agents are resumed first, then the lead;</item>
/// <item>their panes are closed, the first one's by the user and the others' by the lead, and their conversations opened from Sessions, while SicTerm stays open;</item>
/// <item>they are asked to exit, and are resumed in their panes.</item>
/// </list>
/// After each: joined within <see cref="JoinLimit"/>, with the first start's limits on the command line and nothing typed anywhere; the reply is given to
/// a wait, the open request is interrupted, for its reason, and a new one is answered. Direct is off after a restart until it is turned on, and as it was
/// otherwise, and nothing of before wakes the lead. Then each is used by hand, ended by a command typed there and resumed, and is the user's until it is handed back; and the lead goes on
/// to another conversation, which ends the team. What the lead calls, it calls through sic.exe with its own pane's token, as its agent would; that the
/// agent does so by itself is not part of this.
/// </summary>
internal sealed partial class RigRun
{
    private static readonly TimeSpan JoinLimit = TimeSpan.FromSeconds(15), WakeLook = TimeSpan.FromSeconds(8);

    /// <summary>The lead, once for each conversation it was in; none in a run whose lead is the rig's stand-in.</summary>
    private readonly List<Member> _leads = [];

    private async Task JoinedAsync(RigClient client, string workspace, CancellationToken stop)
    {
        var lead = new Member("lead", Restarts.Tools.Single(), workspace);
        _leads.Add(lead);
        await StepAsync("lead:start", async () =>
        {
            var opened = await AsLeadAsync(client, lead, () => client.CallAsync("open_pane", new JsonObject { ["agent"] = lead.Tool, ["folder"] = workspace, ["direct"] = true }, OpenTimeout, stop), stop);
            lead.Id = Str(opened, "pane_id") ?? throw new InvalidOperationException("open_pane returned no pane_id.");
            await DirectAsync(client, null, wake: false, stop);
            lead.Word = await TypedTurnAsync(client, lead, stop);
            lead.Session = await SessionAsync(client, lead, stop);
            return true;
        });
        _wslLead = lead.Id;
        await EachAsync(client, "start", stop, member => BeginAsync(client, member, stop));
        await EachAsync(client, "first", stop, member => FirstAsync(client, member, stop));
        Going("No sub-agent was started and answered.");

        // ---- SicTerm quits: the lead first ----
        await PartedAsync(client, "quit", stop);
        client = await _restart!(false, data => AskedToExit(data, "first_quit"));
        await RestartedAsync(client, "quit", stop);
        await BackInAsync(client, wider: true, stop);
        await ResumeLeadAsync(client, "quit", stop);
        await EachAsync(client, "quit:lead_alone", stop, async member =>
        {
            await ApartAsync(client, member, "it has not been resumed", stop);
            await RefusedAsAsync(client, member, "direct_off", stop);
            await DirectAsync(client, true, null, stop);
            try { await RefusedAsAsync(client, member, "not_joined", stop); }
            finally { await DirectAsync(client, false, null, stop); }
        });
        await EachAsync(client, "quit:joined", stop, async member =>
        {
            await ResumedAsync(client, member, "quit", stop);
            await JoinedSoonAsync(client, member, "quit", member.Resumed, "lead", stop);
            await RefusedAsAsync(client, member, "direct_off", stop);
        });
        await TogetherAsync(client, "quit", "sicterm_restarted", directOn: false, stop);

        // ---- ended hard: the sub-agents first ----
        await PartedAsync(client, "hard", stop);
        client = await _restart!(true, _ => { });
        await RestartedAsync(client, "hard", stop);
        await BackInAsync(client, wider: false, stop);
        await EachAsync(client, "hard:alone", stop, async member =>
        {
            await ResumedAsync(client, member, "hard", stop);
            await ApartAsync(client, member, "its lead has not been resumed", stop);
        });
        await ResumeLeadAsync(client, "hard", stop);
        var since = DateTime.UtcNow;
        await EachAsync(client, "hard:joined", stop, async member =>
        {
            await JoinedSoonAsync(client, member, "hard", since, "lead", stop);
            await RefusedAsAsync(client, member, "direct_off", stop);
        });
        await TogetherAsync(client, "hard", "sicterm_restarted", directOn: false, stop);

        // ---- closed, and opened from Sessions ----
        await PartedAsync(client, "closed", stop);
        var byUser = true;
        await EachAsync(client, "closed:joined", stop, async member =>
        {
            var (agent, by) = (Str(await PaneAsync(client, member, stop), "agent"), byUser);
            byUser = false;
            var closed = by ? await client.CallAsync("close_pane", new JsonObject { ["pane_id"] = member.Id }, OpenTimeout, stop) : await LeadAsync(client, "close", new JsonObject { ["pane"] = member.Pane }, OpenTimeout, stop);
            if (closed?["closed"]?.GetValue<bool>() != true) throw new InvalidOperationException("Its pane stayed open: " + closed?.ToJsonString());
            member.Facts["closed_by"] = by ? "the user" : "its lead";
            await GoneAsync(member, stop);
            member.Asked = await AskedAsync(member, stop);
            var before = member.Id;
            await OpenSavedAsync(client, member, agent, stop);
            if (member.Id == before) throw new InvalidOperationException("It has the pane id of the closed one.");
            await ResumedAsync(client, member, "closed", stop);
            await JoinedSoonAsync(client, member, "closed", member.Resumed, "lead", stop);
        });
        await TogetherAsync(client, "closed", "session_ended", directOn: true, stop);

        // ---- ended, and resumed in its pane ----
        await PartedAsync(client, "ended", stop);
        await EachAsync(client, "ended:joined", stop, async member =>
        {
            await ExitAsync(client, member, "ended", stop);
            await ResumedAsync(client, member, "ended", stop);
            await JoinedSoonAsync(client, member, "ended", member.Resumed, "lead", stop);
        });
        await TogetherAsync(client, "ended", "session_ended", directOn: true, stop);

        // ---- used by hand ----
        await EachAsync(client, "by_hand", stop, async one =>
        {
            await SettledAsync(client, one, stop);
            one.Word = await TypedTurnAsync(client, one, stop);
            if (Str(await StateAsync(client, one, stop), "control") != "user") throw new InvalidOperationException("It is not the user's after a request was typed into it.");
            await client.CallAsync("send_input", new JsonObject { ["pane_id"] = one.Id, ["text"] = one.Tool == RestartRules.Claude ? "/exit" : "/quit", ["enter"] = true }, CallTimeout, stop);
            await GoneAsync(one, stop);
            await WaitForAsync("its pane to have ended", JoinLimit, async due => (await StateAsync(client, one, due))["is_running"]?.GetValue<bool>() == false, stop);
            await ResumedAsync(client, one, "by_hand", stop);
            await JoinedSoonAsync(client, one, "by_hand", one.Resumed, "user", stop);
            await RefusedAsAsync(client, one, "taken_over", stop, "read");
            await client.CallAsync("set_control", new JsonObject { ["pane_id"] = one.Id, ["to"] = "lead" }, CallTimeout, stop);
            var read = await LeadAsync(client, "read", new JsonObject { ["pane"] = one.Pane }, CallTimeout, stop);
            if (read?.ToJsonString().Contains(one.Word, StringComparison.Ordinal) != true) throw new InvalidOperationException("Handed back, it is not read: " + read?.ToJsonString());
        });
        await EachAsync(client, "transcript", stop, member => TranscriptAsync(member, stop));

        // ---- the lead in another conversation ----
        await StepAsync("lead:another_conversation", async () =>
        {
            await SettledAsync(client, lead, stop);
            await client.CallAsync("send_input", new JsonObject { ["pane_id"] = lead.Id, ["text"] = lead.Tool == RestartRules.Claude ? "/clear" : "/new", ["enter"] = true }, CallTimeout, stop);
            await Task.Delay(TimeSpan.FromSeconds(3), stop);
            var other = new Member("lead", lead.Tool, workspace) { Id = lead.Id };
            other.Word = await TypedTurnAsync(client, other, stop);
            // Codex leaves no word of it by itself: SicTerm looks as the lead next calls (below).
            if (lead.Tool == RestartRules.Claude) await WaitForAsync("the lead's other conversation", JoinLimit, async due => (other.Session = Str(await StateAsync(client, lead, due), "session_id")) is { Length: > 0 } now && now != lead.Session, stop);
            _leads.Add(other);
            return true;
        });
        await EachAsync(client, "lead_elsewhere", stop, async member =>
        {
            // Codex says nothing of it: it is looked at as the lead calls.
            await RefusedAsAsync(client, member, "other_conversation", stop);
            if (_leads[^1].Session is null)
            {
                var now = Str(await StateAsync(client, _leads[0], stop), "conversation");
                if (now is not { Length: > 0 } || now == _leads[0].Session) throw new InvalidOperationException("The lead is not known to be in another conversation: " + (now ?? "none") + ".");
                _leads[^1].Session = now;
            }
            await ApartAsync(client, member, "its lead is in another conversation", stop, "started in another conversation of this pane, which alone gets its results and transcript, sends to it or ends its turn");
            var agent = Str(await PaneAsync(client, member, stop), "agent");
            await client.CallAsync("close_pane", new JsonObject { ["pane_id"] = member.Id }, OpenTimeout, stop);
            await GoneAsync(member, stop);
            await OpenSavedAsync(client, member, agent, stop);
            var answer = await client.CallAsync("resume_pane", new JsonObject { ["pane_id"] = member.Id }, ResumeLimit, stop);
            var (state, pane) = (await StateAsync(client, member, stop), await PaneAsync(client, member, stop));
            if (answer?["is_running"]?.GetValue<bool>() != true || Str(answer, "session_id") != member.Session) throw new InvalidOperationException("It was not resumed: " + answer?.ToJsonString());
            if (state["record"]?.GetValue<bool>() != false || Str(state, "lead_id") is not null || Str(pane, "role") is not null) throw new InvalidOperationException("With the lead elsewhere its conversation is not an ordinary one: " + state.ToJsonString());
            member.Finished = true;
        });
    }

    /// <summary>Ends the run once none of its sub-agents goes on.</summary>
    private void Going(string otherwise)
    {
        if (_members.All(member => member.Ended is not null)) throw new InvalidOperationException(otherwise);
    }

    // ---- before they are parted, and after ----

    /// <summary>Each has a reply that its lead has not collected, and is at work on another request.</summary>
    private async Task PartedAsync(RigClient client, string how, CancellationToken stop)
    {
        Going("No sub-agent goes on.");
        await EachAsync(client, how + ":a_reply_left", stop, async member =>
        {
            var (first, second, whole) = WslTeamRules.NewWord();
            member.Waiting = (await MessageAsync(client, member.Pane, WslTeamRules.Join(first, second), stop), whole);
            await WaitForAsync("its reply", ReplyLimit, async due => StatusOf(await StateAsync(client, member, due), member.Waiting.Turn) switch
            {
                "done" => true, "working" or "blocked" => false, "quota" => throw new RunStop(RigRules.Quota, "The sub-agent stopped at its usage limit."), var other => throw new InvalidOperationException("The turn is " + other + ".")
            }, stop);
            member.Word = whole;
        });
        await EachAsync(client, how + ":at_work", stop, async member =>
        {
            var (first, second, _) = WslTeamRules.NewWord();
            member.Open = await MessageAsync(client, member.Pane, RestartRules.Endless(first, second), stop);
            await WaitForAsync("its work", TimeSpan.FromSeconds(30), async due => Str(await StateAsync(client, member, due), "state") == "working", stop);
        });
        await Task.Delay(TimeSpan.FromSeconds(3), stop);
        await EachAsync(client, how + ":still_at_work", stop, async member =>
        {
            if (StatusOf(await StateAsync(client, member, stop), member.Open) != "working") throw new InvalidOperationException("It had finished before it was parted from its lead, so this shows nothing. Running it again may do.");
        });
    }

    private static string? StatusOf(JsonObject state, string turn) => Str((state["turns"] as JsonArray ?? []).FirstOrDefault(item => Str(item, "id") == turn), "status");

    /// <summary>The settings of the run's own once SicTerm runs again, which kept none of them; and what everyone had been asked by then, by the transcripts.</summary>
    private async Task BackInAsync(RigClient client, bool wider, CancellationToken stop)
    {
        await StepAsync("configure_teams", () => ConfigureTeamsAsync(client, stop));
        await EachAsync(client, "asked_so_far", stop, async member =>
        {
            await ProfileAsync(client, member, wider ? RestartRules.Profile(member.Tool).Wider : null, stop);
            member.Asked = await AskedAsync(member, stop);
        });
        _leads[0].Asked = await AskedAsync(_leads[0], stop);
    }

    private async Task ResumeLeadAsync(RigClient client, string how, CancellationToken stop) => await StepAsync(how + ":lead", async () =>
    {
        var lead = _leads[0];
        var answer = await AsLeadAsync(client, lead, () => client.CallAsync("resume_pane", new JsonObject { ["pane_id"] = lead.Id }, ResumeLimit, stop), stop);
        if (answer?["is_running"]?.GetValue<bool>() != true || Str(answer, "session_id") != lead.Session) throw new InvalidOperationException("The lead was not resumed: " + answer?.ToJsonString());
        var state = await StateAsync(client, lead, stop);
        if (state["equipped"]?.GetValue<bool>() != true || state["direct"]?.GetValue<bool>() != false) throw new InvalidOperationException("The lead has no tools, or Direct is on by itself: " + state.ToJsonString());
        await DirectAsync(client, null, wake: false, stop);
        return true;
    });

    /// <summary>
    /// Once they are joined: nothing wakes the lead, though it has replies to collect and Auto-Wake is on; each reply is given once and the open request
    /// is interrupted, for its reason; and a new one is answered.
    /// </summary>
    private async Task TogetherAsync(RigClient client, string how, string kind, bool directOn, CancellationToken stop)
    {
        Going("No sub-agent was joined to its lead again.");
        await StepAsync(how + ":no_wake", async () =>
        {
            if ((await StateAsync(client, _leads[0], stop))["direct"]?.GetValue<bool>() != directOn) throw new InvalidOperationException("Direct is not " + (directOn ? "on, as it was." : "off."));
            await SettledAsync(client, _leads[0], stop);
            var before = await AskedAsync(_leads[0], stop);
            if (!directOn && !before.SequenceEqual(_leads[0].Asked)) _wslWrong.Add("lead " + how + ": something was typed to it as it was resumed.");
            await DirectAsync(client, true, wake: true, stop);
            await Task.Delay(WakeLook, stop);
            await DirectAsync(client, null, wake: false, stop);
            if (!(await AskedAsync(_leads[0], stop)).SequenceEqual(before)) _wslWrong.Add("lead " + how + ": it was woken by what was there before.");
            return true;
        });
        await EachAsync(client, how + ":collected", stop, async member =>
        {
            var pending = await PendingAsync(client, member, stop);
            if (!pending.SequenceEqual([member.Waiting.Turn, member.Open])) _wslWrong.Add($"{member.Name} {how}: its lead has {string.Join(" and ", pending)} to hear of, not {member.Waiting.Turn} and {member.Open}.");
            var reply = await WaitOnceAsync(client, member.Pane, member.Waiting.Turn, 2, stop);
            if (Str(reply, "status") != "done" || Str(reply, "reply")?.Contains(member.Waiting.Word, StringComparison.Ordinal) != true) throw new InvalidOperationException("The reply that was left is not given: " + reply?.ToJsonString());
            var open = await WaitOnceAsync(client, member.Pane, member.Open, 2, stop);
            if (Str(open, "status") != "interrupted" || Str(open, "kind") != kind) throw new InvalidOperationException("The request it was at work on is not interrupted by " + kind + ": " + open?.ToJsonString());
            if ((await PendingAsync(client, member, stop)).Count > 0) _wslWrong.Add($"{member.Name} {how}: what was collected is still to be heard of.");
            if (!(await AskedAsync(member, stop)).SequenceEqual(member.Asked)) _wslWrong.Add($"{member.Name} {how}: something was typed to it as it was resumed.");
        });
        await EachAsync(client, how + ":answers_again", stop, async member =>
        {
            await SettledAsync(client, member, stop);
            var (first, second, whole) = WslTeamRules.NewWord();
            // Too long to be typed, it is a brief in the sub-agent's own folder, which it has to be allowed to read.
            var turn = await MessageAsync(client, member.Pane, RestartRules.Briefed(first, second), stop);
            await ReplyAsync(client, $"{member.Name}:{how}:reply", member.Pane, turn, member.Id, whole, stop);
            member.Word = whole;
            member.Facts[how] = "joined, collected, interrupted, answered " + turn;
        });
    }

    /// <summary>Joined to the lead again soon after both ran, in the control it should be, by itself.</summary>
    private async Task JoinedSoonAsync(RigClient client, Member member, string how, DateTime since, string control, CancellationToken stop)
    {
        JsonObject state = [];
        while (true)
        {
            state = await StateAsync(client, member, stop);
            if (state["joined"]?.GetValue<bool>() == true && Str(state, "lead_id") == _wslLead) break;
            if (DateTime.UtcNow - since > JoinLimit) throw new InvalidOperationException($"It was not joined to its lead within {JoinLimit.TotalSeconds} seconds: {Str(state, "not_joined")}.");
            await Task.Delay(250, stop);
        }
        member.Facts[how + ":joined_after_ms"] = (int)(DateTime.UtcNow - since).TotalMilliseconds;
        if (Str(state, "control") != control) throw new InvalidOperationException($"It was joined in the control of the {Str(state, "control")}, not of the {control}.");
        await PassOfferAsync(client, member, stop);
    }

    /// <summary>Not joined, for that reason, and so told to the lead that asks, or in the words of <paramref name="toLead"/>.</summary>
    private async Task ApartAsync(RigClient client, Member member, string reason, CancellationToken stop, string? toLead = null)
    {
        string? said = null;
        var there = await RigDriverRules.PollAsync(JoinLimit, Poll, async due => (said = Str(await StateAsync(client, member, due), "not_joined")) == reason, stop);
        if (!there) throw new InvalidOperationException($"It says “{said}”, not “{reason}”.");
        if ((await StateAsync(client, member, stop))["joined"]?.GetValue<bool>() != false) throw new InvalidOperationException("It is joined all the same.");
        if ((await StateAsync(client, _leads[0], stop))["is_running"]?.GetValue<bool>() != true) return;
        var told = (await LeadAsync(client, "ls", [], CallTimeout, stop))?["not_joined"] as JsonArray ?? [];
        if (Str(told.FirstOrDefault(item => Str(item, "pane") == member.Pane), "reason") != (toLead ?? reason)) throw new InvalidOperationException("Its lead's ls does not say so: " + told.ToJsonString());
    }

    private async Task RefusedAsAsync(RigClient client, Member member, string code, CancellationToken stop, string method = "send")
    {
        try
        {
            var answer = await LeadAsync(client, method, method == "send" ? new() { ["pane"] = member.Pane, ["message"] = "Reply with the word no." } : new() { ["pane"] = member.Pane }, TimeSpan.FromSeconds(60), stop);
            throw new InvalidOperationException($"A {method} was not refused: {answer?.ToJsonString()}");
        }
        catch (RigCallException refused) when (refused.Code == code) { }
    }

    private async Task<List<string>> PendingAsync(RigClient client, Member member, CancellationToken stop) =>
        [.. ((await LeadAsync(client, "ls", [], CallTimeout, stop))?["children"] as JsonArray ?? []).Where(item => Str(item, "pane") == member.Pane).SelectMany(item => item!["pending_turns"] as JsonArray ?? []).Select(item => Str(item, "turn") ?? "")];

    // ---- one agent ----

    private async Task<JsonObject> StateAsync(RigClient client, Member member, CancellationToken stop) =>
        await client.CallAsync("team_state", new JsonObject { ["pane_id"] = member.Id }, CallTimeout, stop) as JsonObject ?? throw new InvalidOperationException("team_state said nothing.");

    private Task<JsonNode?> DirectAsync(RigClient client, bool? on, bool? wake, CancellationToken stop) =>
        client.CallAsync("set_direct", new JsonObject { ["pane_id"] = _leads[0].Id, ["on"] = on, ["auto_wake"] = wake }, CallTimeout, stop);

    /// <summary>What starts the lead, with the run's model for it alone: the sub-agents' starts have their own, and Settings' options as they are.</summary>
    private async Task<JsonNode?> AsLeadAsync(RigClient client, Member lead, Func<Task<JsonNode?>> start, CancellationToken stop)
    {
        Task<JsonNode?> SetAsync(JsonNode arguments) => client.CallAsync("set_agent", new JsonObject { ["agent"] = lead.Tool, ["arguments"] = arguments }, CallTimeout, stop);
        if (Restarts.ModelOf(lead.Tool) is not { } model) return await start();
        var before = (await SetAsync(new JsonArray("--model", model)))!["before"]!.DeepClone();
        try { return await start(); }
        finally { await SetAsync(before); }
    }

    /// <summary>A request typed by hand, answered with a word of its own.</summary>
    private async Task<string> TypedTurnAsync(RigClient client, Member member, CancellationToken stop)
    {
        await SettledAsync(client, member, stop);
        var (first, second, whole) = WslTeamRules.NewWord();
        await client.CallAsync("send_input", new JsonObject { ["pane_id"] = member.Id, ["text"] = WslTeamRules.Join(first, second), ["enter"] = true }, CallTimeout, stop);
        await WaitForAsync("the word it was asked for", ReplyLimit, async due =>
        {
            var screen = await ScreenAsync(client, member.Id, due);
            if (WslTeamRules.Shows(screen, whole)) return true;
            Stopped(screen);
            return false;
        }, stop);
        await Task.Delay(TimeSpan.FromSeconds(3), stop);
        return whole;
    }

    private async Task<string> SessionAsync(RigClient client, Member member, CancellationToken stop)
    {
        string? session = null;
        await WaitForAsync("its session", TimeSpan.FromSeconds(20), async due => (session = Str(await PaneAsync(client, member, due), "session_id")) is { Length: > 0 }, stop);
        return session!;
    }

    /// <summary>Drawn, and still for a moment: what is typed before that would be lost. Its question about a folder ends the part, as anywhere.</summary>
    private async Task SettledAsync(RigClient client, Member member, CancellationToken stop)
    {
        await PassOfferAsync(client, member, stop);
        string? last = null;
        await WaitForAsync("its screen to be still", RestLimit, async due =>
        {
            var screen = await ScreenAsync(client, member.Id, due);
            Stopped(screen);
            var words = RestartRules.Words(screen);
            var still = words.Length > 0 && words == last;
            last = words;
            if (!still) await Task.Delay(1000, due);
            return still;
        }, stop);
    }

    /// <summary>
    /// Codex's offer of an update, which stands in front of its input after a start, is passed over with Escape. In a sub-agent that is a key of the user's:
    /// it is then handed back, if it was its lead's before.
    /// </summary>
    private async Task PassOfferAsync(RigClient client, Member member, CancellationToken stop)
    {
        if (member.Tool != RestartRules.Codex) return;
        string? screen = null;
        await RigDriverRules.PollAsync(TimeSpan.FromSeconds(10), Poll, async due => !string.IsNullOrWhiteSpace(screen = await ScreenAsync(client, member.Id, due)), stop);
        await Task.Delay(1500, stop);
        if (!RestartRules.OffersUpdate(await ScreenAsync(client, member.Id, stop))) return;
        var before = _leads.Contains(member) ? null : Str(await StateAsync(client, member, stop), "control");
        await client.CallAsync("send_input", new JsonObject { ["pane_id"] = member.Id, ["text"] = "\u001b" }, CallTimeout, stop);
        member.Facts["update_offer_skipped"] = true;
        await WaitForAsync("the offer to go", TimeSpan.FromSeconds(10), async due => !RestartRules.OffersUpdate(await ScreenAsync(client, member.Id, due)), stop);
        if (RestartRules.HandsBack(before, _leads.Contains(member) ? null : Str(await StateAsync(client, member, stop), "control"))) await client.CallAsync("set_control", new JsonObject { ["pane_id"] = member.Id, ["to"] = "lead" }, CallTimeout, stop);
    }

    /// <summary>Asked to exit in its pane, which stays, at work or not.</summary>
    private async Task ExitAsync(RigClient client, Member member, string how, CancellationToken stop)
    {
        var ended = await client.CallAsync("exit_pane", new JsonObject { ["pane_id"] = member.Id, ["shown"] = true }, ResumeLimit, stop);
        member.Facts[how + ":exit"] = ended?.DeepClone();
        if (ended?["is_running"]?.GetValue<bool>() != false) throw new InvalidOperationException("It did not end when it was asked to: " + ended?.ToJsonString());
        if (ended["by_itself"]?.GetValue<bool>() != true) _wslWrong.Add($"{member.Name} {how}: it did not end by itself when it was asked to.");
        await GoneAsync(member, stop);
        member.Asked = await AskedAsync(member, stop);
    }

    private Task GoneAsync(Member member, CancellationToken stop) => WaitForAsync("its process to end", TimeSpan.FromSeconds(15), async due => await FindWordsAsync(member, due) is null, stop);

    /// <summary>Its conversation, opened from Sessions in a pane of its own, which is what is meant by it from here on.</summary>
    private async Task OpenSavedAsync(RigClient client, Member member, string? agent, CancellationToken stop)
    {
        var opened = await client.CallAsync("open_saved", new JsonObject { ["agent"] = agent, ["session_id"] = member.Session }, TimeSpan.FromSeconds(90), stop);
        member.Id = Str(opened, "pane_id") ?? throw new InvalidOperationException("open_saved returned no pane_id.");
        if (member.Linux) await NoteAsync("pane=" + member.Id, stop);
        member.Pane = Str(await StateAsync(client, member, stop), "pane")!;
    }

    /// <summary>Every request in its transcript, in order: SicTerm types none by itself.</summary>
    private async Task<IReadOnlyList<string>> AskedAsync(Member member, CancellationToken stop) =>
        RestartRules.Asked(member.Tool, member.Linux ? await _linux!.RunAsync(RestartRules.ReadTranscript, LinuxLimit, stop, member.Session!) : await ReadSharedAsync(TranscriptOf(member), stop));

    // ---- the lead's calls ----

    /// <summary>One of a real lead's calls, by sic.exe in its place. A refusal is thrown as the rig's own are, and a start's answer names the pane as they do.</summary>
    private async Task<JsonNode?> RealLeadAsync(RigClient client, string method, JsonObject parameters, CancellationToken stop)
    {
        var ran = await client.CallAsync("team_cli", new JsonObject { ["pane_id"] = _leads[0].Id, ["arguments"] = Listed(RestartRules.Command(method, parameters)) }, TimeSpan.FromSeconds(110), stop);
        if (ran?["answer"] is not JsonObject answer) throw new InvalidOperationException("sic " + method + " gave no answer: " + Str(ran, "text") + Str(ran, "error"));
        if (Str(answer, "refused") is { } code) throw new RigCallException("sic " + method, code, Str(answer, "message") ?? "", null);
        if (method == "spawn")
            answer["pane_id"] = Str((await client.CallAsync("list_panes", null, CallTimeout, stop) as JsonArray ?? []).FirstOrDefault(item => Str(item, "team_name") == Str(answer, "pane")), "pane_id");
        return answer;
    }
}
