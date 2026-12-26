using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Rig;

namespace Sic.RigDriver;

/// <summary>
/// The rig's <c>--restarts</c> run: real Claude Code and Codex sub-agents, on this PC and in a WSL distribution, whose SicTerm is ended and started
/// again on the same data folder, and who are then resumed. The lead is the rig's stand-in. All of them go through the same restarts together:
/// <list type="number">
/// <item>each is started and answers with a word;</item>
/// <item>SicTerm quits. Their profiles allow everything from then on, and name another model. Each is resumed and answers with a word only who has the first one can make;</item>
/// <item>SicTerm is ended hard, its own process alone. Codex's conversations are struck out of the saved layout, so that they have to be found by their
/// first request. The profiles are deleted. Each is resumed, and Claude Code answers once more;</item>
/// <item>SicTerm quits. Codex's conversations are struck out again, and their first request is made another one: the resume has to be refused.
/// Claude Code is resumed in a tab that is never shown, and has to exit there when it is asked to.</item>
/// </list>
/// After each start the agent's process is asked for its command line, which has to say of what it may do just what the first start's said. One that
/// fails, or whose allowance is used up, leaves the others to go on.
/// </summary>
internal sealed partial class RigRun
{
    private sealed class Member(string place, string tool, string folder)
    {
        public string Place { get; } = place;
        public string Tool { get; } = tool;
        public string Folder { get; } = folder;
        public string Name { get; } = place + "-" + tool;
        public string Profile { get; } = "check-" + place + "-" + tool;
        public bool Linux => Place == RestartRules.Wsl;
        public string Id = "", Pane = "", Turn = "", Word = "";
        /// <summary>The pane it was started in.</summary>
        public string First = "";
        private readonly HashSet<string> _panes = new(StringComparer.Ordinal);
        /// <summary>The turn whose reply its lead has not collected, with the word in it, and the one it is at work on (RejoinRun.cs).</summary>
        public (string Turn, string Word) Waiting = ("", "");
        public string Open = "";
        /// <summary>When it was last asked to be resumed.</summary>
        public DateTime Resumed;
        /// <summary>Every request in its transcript as it was last parted from its lead.</summary>
        public IReadOnlyList<string> Asked = [];
        public string? Session;
        /// <summary>How many requests it was given after a restart.</summary>
        public int Again;
        public IReadOnlyList<string> Limits = [];
        /// <summary>How it ended; null while it goes on.</summary>
        public string? Ended;
        /// <summary>Its last step is done.</summary>
        public bool Finished;
        public JsonObject Facts { get; } = [];

        /// <summary>
        /// A text in which every pane it was in is the first one. On this PC it keeps its folder of briefs in another pane; in a distribution that folder is the
        /// pane's, and so a new one once it was closed and opened again. No other sub-agent's is taken for its own.
        /// </summary>
        public string AsFirst(string text)
        {
            _panes.Add(Id);
            return Linux ? _panes.Aggregate(text, (now, pane) => now.Replace("/briefs/" + pane, "/briefs/" + First, StringComparison.Ordinal)) : text;
        }
    }

    private static readonly TimeSpan ResumeLimit = TimeSpan.FromSeconds(90), RestLimit = TimeSpan.FromSeconds(45);

    private readonly List<Member> _members = [];
    private readonly JsonObject _restartFacts = [];
    /// <summary>Ends SicTerm, by itself or hard, does what is to be done while it is ended, and starts it again on the same data folder.</summary>
    private Func<bool, Action<string>, Task<RigClient>>? _restart;
    private Func<IReadOnlyList<int>>? _tree;
    private RunStop? _early;

    private RestartOptions Restarts => options.Restarts!;

    private async Task RestartsAsync(RigClient client, string workspace, CancellationToken stop)
    {
        Exception? failed = null;
        // The one that is there now, whoever ended the one before.
        var restart = _restart!;
        _restart = async (hard, between) => client = await restart(hard, between);
        try
        {
            if (Restarts.Places.Contains(RestartRules.Wsl))
            {
                _linux = new WslShell(Wsl.Distribution);
                await StepAsync("wsl_folder", async () =>
                {
                    var made = (await _linux.RunAsync(WslTeamRules.MakeFolder, LinuxLimit, stop, Wsl.Parent ?? "", Guid.NewGuid().ToString("N"))).Split('\n');
                    (_wslHome, _wslRoot) = (made[0], made[1]);
                    return true;
                });
                await NoteAsync("instance=" + Str(await CallWslAsync(client, "wsl_state", null, CallTimeout, stop), "instance"), stop);
                _wslOn = true;
                _restartFacts["agents"] = (await StepAsync("wsl_enable", () => CallWslAsync(client, "wsl_enable", null, EnableLimit, stop)))?["agents"]?.DeepClone();
                await FoldersAsync(client, stop, In("claude"), In("codex"));
            }
            foreach (var place in Restarts.Places)
                foreach (var tool in Restarts.Tools)
                {
                    var folder = place == RestartRules.Wsl ? In(tool) : Path.Combine(workspace, tool);
                    if (place == RestartRules.Pc) Directory.CreateDirectory(folder);
                    _members.Add(new(place, tool, folder));
                }

            await StepAsync("configure_teams", () => ConfigureTeamsAsync(client, stop));
            foreach (var member in _members) await ProfileAsync(client, member, RestartRules.Profile(member.Tool).First, stop);
            if (Restarts.Joined) await JoinedAsync(client, workspace, stop);
            else await LimitsAsync(client, workspace, stop);
        }
        // Kept until the distribution is off again: that is done here, whatever this was.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failed = exception;
            await CaptureScreensAsync(client);
        }
        if (_wslOn)
        {
            using var late = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await StepAsync("wsl_disable", () => CallWslAsync(client, "wsl_disable", null, TimeSpan.FromSeconds(80), late.Token)); }
            catch (Exception exception) when (failed is not null && exception is not OutOfMemoryException) { }
        }
        // What each was stopped by says more than that none is left.
        if (failed is not null && _early is null && _wslWrong.Count == 0) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        if (_wslWrong.Count > 0) throw new InvalidOperationException(string.Join(" ", _wslWrong));
        if (_early is not null) throw _early;
    }

    private Task<JsonNode?> ConfigureTeamsAsync(RigClient client, CancellationToken stop) =>
        client.CallAsync("configure_teams", new JsonObject { ["allow_agent_teams"] = true, ["auto_approve_first_spawn"] = "auto", ["spawn_answer"] = "allow" }, CallTimeout, stop);

    private async Task LimitsAsync(RigClient client, string workspace, CancellationToken stop)
    {
        _wslLead = Str(await StepAsync("open_lead", () => client.CallAsync("open_lead", new JsonObject { ["folder"] = workspace }, OpenTimeout, stop)), "pane_id")
            ?? throw new InvalidOperationException("open_lead returned no pane_id.");
        await EachAsync(client, "start", stop, member => BeginAsync(client, member, stop));
        await EachAsync(client, "first", stop, member => FirstAsync(client, member, stop));
        if (_members.All(member => member.Ended is not null)) throw new InvalidOperationException("No sub-agent was started and answered.");

        client = await _restart!(false, data => AskedToExit(data, "first_quit"));
        await RestartedAsync(client, "quit", stop);
        foreach (var member in _members.Where(member => member.Ended is null)) await ProfileAsync(client, member, RestartRules.Profile(member.Tool).Wider, stop);
        await EachAsync(client, "after_quit:resume", stop, member => ResumedAsync(client, member, "after_quit", stop));
        await EachAsync(client, "after_quit:reply", stop, member => AgainAsync(client, member, stop));

        client = await _restart(true, data => StrikeCodex(data, unknown: false));
        await RestartedAsync(client, "hard", stop);
        foreach (var member in _members.Where(member => member.Ended is null)) await ProfileAsync(client, member, null, stop);
        await EachAsync(client, "after_hard:resume", stop, member => ResumedAsync(client, member, "after_hard", stop));
        await EachAsync(client, "after_hard:reply", stop, member => AgainAsync(client, member, stop), RestartRules.Claude);
        await EachAsync(client, "after_hard:at_rest", stop, member => RestAsync(client, member, stop), RestartRules.Codex);
        await EachAsync(client, "transcript", stop, member => TranscriptAsync(member, stop));

        if (!Restarts.Tools.Contains(RestartRules.Claude)) _restartFacts["exit_unseen"] = "not checked: Claude Code is not in this run";
        if (_members.Any(member => member.Ended is null))
        {
            client = await _restart(false, data => { AskedToExit(data, "second_quit"); StrikeCodex(data, unknown: true); });
            await RestartedAsync(client, "unknown", stop);
            await EachAsync(client, "unknown:refused", stop, member => RefusedAsync(client, member, stop), RestartRules.Codex);
            // No screen is read of it, which would show it.
            await EachAsync(client, "unseen:exit", stop, member => ExitUnseenAsync(client, member, stop), RestartRules.Claude, capture: false);
        }
    }

    /// <summary>One step for each sub-agent that still goes on, or for those of one <paramref name="tool"/>. What stops one is told with it and leaves the others.</summary>
    private async Task EachAsync(RigClient client, string step, CancellationToken stop, Func<Member, Task> work, string? tool = null, bool capture = true)
    {
        foreach (var member in _members.Where(member => member.Ended is null && (tool is null || member.Tool == tool)).ToArray())
        {
            try { await StepAsync(member.Name + ":" + step, async () => { await work(member); return true; }); }
            catch (RunStop early) when (early.Status is RigRules.Quota or RigRules.Blocked)
            {
                member.Ended = early.Status + " at " + step + ": " + early.Message;
                _early ??= early;
            }
            catch (Exception exception) when (exception is InvalidOperationException or RigCallException { Code: not ("closed" or "closing") } or TimeoutException or IOException || exception is RunStop)
            {
                member.Ended = RigRules.Fail + " at " + step + ": " + exception.Message;
                _wslWrong.Add(member.Name + " at " + step + ": " + exception.Message);
            }
            if (!capture || member.Ended is null || member.Id.Length == 0) continue;
            // As it stood; of a pane without a terminal there is nothing to keep.
            try { _captures[member.Name + ":" + step] = await ScreenAsync(client, member.Id, stop); }
            catch (Exception exception) when (exception is RigCallException or TimeoutException) { _captures[member.Name + ":" + step] = exception.Message; }
        }
    }

    /// <summary>Its profile with these options from now on; without any, the profile is deleted.</summary>
    private async Task ProfileAsync(RigClient client, Member member, string[]? arguments, CancellationToken stop)
    {
        var parameters = new JsonObject { ["id"] = member.Profile, ["tool"] = member.Tool, ["mode"] = RestartRules.Profile(member.Tool).Mode, ["arguments"] = arguments is null ? null : Listed(arguments) };
        if (member.Linux) parameters["distribution"] = Wsl.Distribution;
        var now = await client.CallAsync("set_profile", parameters, CallTimeout, stop);
        if (now?["there"]?.GetValue<bool>() != (arguments is not null)) throw new InvalidOperationException(member.Profile + " is not as it was set: " + now?.ToJsonString());
    }

    private async Task BeginAsync(RigClient client, Member member, CancellationToken stop)
    {
        var (first, second, whole) = WslTeamRules.NewWord();
        var parameters = new JsonObject
        {
            ["role"] = member.Name, ["task"] = WslTeamRules.Join(first, second), ["summary"] = "check", ["profile"] = member.Profile, ["folder"] = member.Folder, ["effort"] = "low"
        };
        if (member.Linux) parameters["host"] = "wsl:" + Wsl.Distribution;
        if (Restarts.ModelOf(member.Tool) is { } model) parameters["model"] = model;
        var started = await LeadAsync(client, "spawn", parameters, OpenTimeout, stop);
        member.Id = Str(started, "pane_id") ?? throw new InvalidOperationException("The start named no pane.");
        if (member.Linux) await NoteAsync("pane=" + member.Id, stop);
        member.First = member.Id;
        (member.Pane, member.Turn, member.Word) = (Str(started, "pane")!, Str(started, "turn")!, whole);
    }

    private async Task FirstAsync(RigClient client, Member member, CancellationToken stop)
    {
        await ReplyAsync(client, member.Name + ":word", member.Pane, member.Turn, member.Id, member.Word, stop);
        // Codex is given no session: its pane has one only once its transcript was found.
        await WaitForAsync("its session", TimeSpan.FromSeconds(20), async due => (member.Session = Str(await PaneAsync(client, member, due), "session_id")) is { Length: > 0 }, stop);
        var words = await WordsAsync(member, stop);
        member.Limits = RestartRules.Limits(member.Tool, words);
        member.Facts["session"] = member.Session;
        member.Facts["options"] = Listed(member.Limits);
        // Only a command line that says something of it can show that a later one says the same.
        foreach (var said in new[] { RestartRules.Says(member.Tool, member.Linux), Restarts.ModelOf(member.Tool) ?? "" })
            if (!member.Limits.Any(word => word.Contains(said, StringComparison.Ordinal))) throw new InvalidOperationException("Its command line does not name " + said + ", so nothing can be compared.");
    }

    /// <summary>Its pane is back without its process, and its Resume starts it with the first start's limits and in the same conversation.</summary>
    private async Task ResumedAsync(RigClient client, Member member, string after, CancellationToken stop)
    {
        var pane = await PaneAsync(client, member, stop) ?? throw new InvalidOperationException("Its pane is not there after the restart.");
        if (pane["is_running"]?.GetValue<bool>() != false) throw new InvalidOperationException("Its pane runs before it is resumed.");
        if (await FindWordsAsync(member, stop) is { } old) throw new InvalidOperationException("Its process of before the restart still runs: " + old.Id + ".");
        member.Resumed = DateTime.UtcNow;
        var answer = await client.CallAsync("resume_pane", new JsonObject { ["pane_id"] = member.Id }, ResumeLimit, stop);
        if (answer?["is_running"]?.GetValue<bool>() != true) throw new InvalidOperationException("It was not resumed: " + answer?.ToJsonString());
        if (Str(answer, "session_id") != member.Session) throw new InvalidOperationException("Its pane is linked to " + (Str(answer, "session_id") ?? "no conversation") + ", not to " + member.Session + ".");
        var words = await WordsAsync(member, stop);
        var named = RestartRules.Resumes(member.Tool, words);
        if (named != member.Session) throw new InvalidOperationException("Its command line goes on with " + (named ?? "no conversation") + ", not with " + member.Session + ".");
        if (words.Any(RestartRules.IsRequest)) throw new InvalidOperationException("Its command line has the first request once more.");
        var limits = RestartRules.Limits(member.Tool, words);
        member.Facts[after + ":options"] = Listed(limits);
        if (RestartRules.Differs(member.Tool, member.Limits, [.. limits.Select(member.AsFirst)]) is { } wrong) _wslWrong.Add(member.Name + " " + after + ": its command line has other limits. " + wrong);
    }

    /// <summary>A request typed into its pane, since it has no lead any more, that only who has the last word can answer.</summary>
    private async Task AgainAsync(RigClient client, Member member, CancellationToken stop)
    {
        await RestAsync(client, member, stop);
        var more = WslTeamRules.NewWord().First;
        member.Word += more;
        member.Again++;
        await client.CallAsync("send_input", new JsonObject { ["pane_id"] = member.Id, ["text"] = RestartRules.Again(more), ["enter"] = true }, CallTimeout, stop);
        await WaitForAsync("the word that only its conversation has the beginning of", ReplyLimit, async due =>
        {
            var screen = await ScreenAsync(client, member.Id, due);
            if (WslTeamRules.Shows(screen, member.Word)) return true;
            Stopped(screen);
            return false;
        }, stop);
        // Written down by then, and at rest again.
        await Task.Delay(TimeSpan.FromSeconds(3), stop);
    }

    /// <summary>At rest with its conversation on the screen: a word typed before that would be lost, and SicTerm never quits here with Codex's offer of an update standing.</summary>
    private async Task RestAsync(RigClient client, Member member, CancellationToken stop)
    {
        var passed = false;
        await WaitForAsync("its conversation on its screen", RestLimit, async due =>
        {
            var screen = await ScreenAsync(client, member.Id, due);
            Stopped(screen);
            if (!passed && member.Tool == RestartRules.Codex && RestartRules.OffersUpdate(screen))
            {
                passed = true;
                await client.CallAsync("send_input", new JsonObject { ["pane_id"] = member.Id, ["text"] = "\u001b" }, CallTimeout, due);
                member.Facts["update_offer_skipped"] = true;
                return false;
            }
            return WslTeamRules.Shows(screen, member.Word) && !RestartRules.OffersUpdate(screen);
        }, stop);
        await Task.Delay(TimeSpan.FromSeconds(3), stop);
    }

    /// <summary>Ends its part when its screen says that it goes no further by itself.</summary>
    private static void Stopped(string? screen)
    {
        if (RestartRules.SaysQuota(screen)) throw new RunStop(RigRules.Quota, "The sub-agent stopped at its usage limit.");
        if (WslTeamRules.AsksForTrust(screen)) throw new RunStop(RigRules.Blocked, "The sub-agent asks whether to trust its folder.");
    }

    /// <summary>Its conversation cannot be known: nothing is started, and the pane says why.</summary>
    private async Task RefusedAsync(RigClient client, Member member, CancellationToken stop)
    {
        var answer = await client.CallAsync("resume_pane", new JsonObject { ["pane_id"] = member.Id }, ResumeLimit, stop);
        member.Facts["refused"] = Str(answer, "refused");
        if (answer?["is_running"]?.GetValue<bool>() != false || Str(answer, "session_id") is not null) throw new InvalidOperationException("It was resumed, though its conversation is not known: " + answer?.ToJsonString());
        if (Str(answer, "refused") != member.Name + " was not resumed: no conversation that begins with its first request was found.") throw new InvalidOperationException("It was refused in other words: " + answer?.ToJsonString());
        await Task.Delay(TimeSpan.FromSeconds(2), stop);
        if (await FindWordsAsync(member, stop) is { } started) throw new InvalidOperationException("It was refused, and its agent was started all the same: " + started.Id + ".");
        member.Finished = true;
    }

    /// <summary>Resumed in a tab that is never shown, whose terminal has no page, it ends by itself when it is asked to.</summary>
    private async Task ExitUnseenAsync(RigClient client, Member member, CancellationToken stop)
    {
        var answer = await client.CallAsync("resume_pane", new JsonObject { ["pane_id"] = member.Id, ["unseen"] = true }, ResumeLimit, stop);
        if (answer?["is_running"]?.GetValue<bool>() != true || answer["unseen"]?.GetValue<bool>() != true) throw new InvalidOperationException("It was not resumed in a tab not shown: " + answer?.ToJsonString());
        await WordsAsync(member, stop);
        var ended = await client.CallAsync("exit_pane", new JsonObject { ["pane_id"] = member.Id }, ResumeLimit, stop);
        member.Facts["exit_unseen"] = ended?.DeepClone();
        if (ended?["unseen"]?.GetValue<bool>() != true) throw new InvalidOperationException("Its tab was shown before it had ended: " + ended?.ToJsonString());
        if (ended["is_running"]?.GetValue<bool>() != false || ended["by_itself"]?.GetValue<bool>() != true) throw new InvalidOperationException("It did not end by itself when it was asked to: " + ended.ToJsonString());
        member.Finished = true;
    }

    /// <summary>What it has written itself: every word in the one transcript its first start began, and the limits of that start before the restarts and after them.</summary>
    private async Task TranscriptAsync(Member member, CancellationToken stop)
    {
        var text = member.Linux ? await _linux!.RunAsync(RestartRules.ReadTranscript, LinuxLimit, stop, member.Session!) : await ReadSharedAsync(TranscriptOf(member), stop);
        var worked = RestartRules.Worked(member.Tool, member.AsFirst(text));
        static JsonObject Told(IReadOnlyDictionary<string, IReadOnlyList<string>> fields) => new([.. fields.Select(field => KeyValuePair.Create(field.Key, (JsonNode?)Listed(field.Value)))]);
        member.Facts["worked_under"] = new JsonObject { ["before"] = Told(worked.Before), ["after"] = new JsonArray([.. worked.After.Select(after => (JsonNode?)Told(after))]) };
        if (!text.Contains(member.Word, StringComparison.Ordinal)) throw new InvalidOperationException("Its transcript does not have the last word.");
        foreach (var wrong in RestartRules.Wrong(member.Tool, member.Linux, worked, member.Again, Restarts.ModelOf(member.Tool), member.Folder, member.First)) _wslWrong.Add(member.Name + ": by its transcript, " + wrong);
    }

    /// <summary>A file its agent has open and still writes in.</summary>
    private static async Task<string> ReadSharedAsync(string file, CancellationToken stop)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return await reader.ReadToEndAsync(stop);
    }

    private static string TranscriptOf(Member member)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var (folder, name) = member.Tool == RestartRules.Claude ? (Path.Combine(home, ".claude", "projects"), member.Session + ".jsonl")
            : (Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } own ? own : Path.Combine(home, ".codex"), "sessions"), "rollout-*-" + member.Session + ".jsonl");
        return Directory.GetFiles(folder, name, SearchOption.AllDirectories) is [var file] ? file : throw new InvalidOperationException("There is not one transcript of " + member.Session + ".");
    }

    // ---- while SicTerm is ended ----

    /// <summary>Every agent at rest has to end by itself when a quit asks it to. SicTerm's log says how many were ended by force, or by their supervisor in the distribution.</summary>
    private void AskedToExit(string data, string quit)
    {
        var (forced, byHost) = RestartRules.Quit(File.ReadLines(Path.Combine(data, "sic.log")));
        (_restartFacts[quit + ":ended_by_force"], _restartFacts[quit + ":ended_by_the_distribution"]) = (forced, byHost);
        // Those had no page to read, whichever tab shows by now.
        _restartFacts[quit + ":started_unseen_so_far"] = File.ReadLines(Path.Combine(data, "sic.log")).Count(line => line.Contains("terminal: headless start", StringComparison.Ordinal)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (forced != "0") _wslWrong.Add(quit + ": " + forced + " of the panes did not end when they were asked to.");
        if (byHost != "0") _wslWrong.Add(quit + ": " + byHost + " of the agents in the distribution did not end when they were asked to, and were ended by their supervisor.");
    }

    private void StrikeCodex(string data, bool unknown)
    {
        var ids = _members.Where(member => member is { Tool: RestartRules.Codex, Ended: null }).Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return;
        var file = Path.Combine(data, "layout.json");
        var text = RestartRules.Strike(File.ReadAllText(file), ids, unknown, out var struck);
        if (struck < ids.Count) throw new InvalidOperationException("The saved layout has records of " + struck + " panes, not of " + ids.Count + ".");
        File.WriteAllText(file, text);
    }

    private async Task RestartedAsync(RigClient client, string how, CancellationToken stop)
    {
        if (!_wslOn) return;
        // The distribution is on from the saved settings, and the run's note is still of this SicTerm.
        var state = await CallWslAsync(client, "wsl_state", null, CallTimeout, stop);
        if (state?["on"]?.GetValue<bool>() != true) throw new InvalidOperationException("The distribution is not on after the restart (" + how + "): " + state?.ToJsonString());
    }

    // ---- its process ----

    private async Task<JsonObject?> PaneAsync(RigClient client, Member member, CancellationToken stop) =>
        (await client.CallAsync("list_panes", null, CallTimeout, stop) as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(item => Str(item, "pane_id") == member.Id);

    /// <summary>Its agent's own command line, once it runs.</summary>
    private async Task<IReadOnlyList<string>> WordsAsync(Member member, CancellationToken stop)
    {
        ProcessWords? found = null;
        await WaitForAsync("its agent's process", TimeSpan.FromSeconds(20), async due => (found = await FindWordsAsync(member, due)) is not null, stop);
        return found!.Words;
    }

    /// <summary>
    /// The agent's process as its system has it, not as SicTerm has it: on this PC among those of SicTerm's job, in the distribution among those that
    /// work in its folder. A launcher that hands its words on has the same ones; the program itself is taken before it.
    /// </summary>
    private async Task<ProcessWords?> FindWordsAsync(Member member, CancellationToken stop)
    {
        var option = member.Tool == RestartRules.Claude ? "--permission-mode" : "--ask-for-approval";
        var all = member.Linux
            ? (await _linux!.RunAsync(RestartRules.ListProcesses, LinuxLimit, stop, member.Folder)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(' '))
                .Where(parts => parts is [_, { Length: > 0 }]).Select(parts => (Id: int.Parse(parts[0]), Words: Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])).TrimEnd('\0').Split('\0')))
                .Select(process => new ProcessWords(process.Id, process.Words[0].Split('/')[^1], process.Words))
            : _tree!().Select(CommandLines.Of).OfType<ProcessWords>();
        // A real lead works beside those of this PC, in a conversation of its own.
        return all.Where(process => process.Words.Contains(option) && !_leads.Any(lead => lead.Session is { } its && process.Words.Contains(its))).OrderByDescending(process => process.Name.Equals(member.Tool, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
    }

    // ---- what is left ----

    /// <summary>Once everything has ended: the conversations the run's sub-agents began, each by its own id and only with the run's word in it.</summary>
    private async Task RemoveTranscriptsAsync()
    {
        foreach (var member in _members.Concat(_leads).Where(member => member is { Session: not null, Word.Length: > 0 }))
        {
            var word = member.Word[..20];
            try
            {
                if (!Guid.TryParseExact(member.Session, "D", out _)) throw new InvalidOperationException("Its session has no usable id.");
                if (member.Linux) await _linux!.RunAsync(RestartRules.RemoveTranscript, LinuxLimit, CancellationToken.None, member.Session!, word);
                else
                {
                    var file = TranscriptOf(member);
                    if (!File.ReadAllText(file).Contains(word, StringComparison.Ordinal)) throw new InvalidOperationException("The transcript has not the run's word.");
                    File.Delete(file);
                    if (member.Tool == RestartRules.Claude && Path.GetDirectoryName(file) is { } folder)
                    {
                        // The folder Claude Code keeps beside it, and what is then empty.
                        if (Path.ChangeExtension(file, null) is var beside && Directory.Exists(beside)) Directory.Delete(beside, recursive: true);
                        foreach (var empty in new[] { Path.Combine(folder, "memory"), folder })
                            if (Directory.Exists(empty) && !Directory.EnumerateFileSystemEntries(empty).Any()) Directory.Delete(empty);
                    }
                }
                Record(member.Name + ":transcript_removed", true, 0, member.Session);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                Record(member.Name + ":transcript_removed", false, 0, exception.Message);
                Fail(RigRules.Fail, member.Name + "'s conversation (" + member.Session + ") could not be taken out: " + exception.Message);
            }
        }
    }

    private static JsonArray Listed(IEnumerable<string> items) => new([.. items.Select(item => (JsonNode?)JsonValue.Create(item))]);

    private JsonObject RestartResult()
    {
        var members = new JsonObject();
        foreach (var member in _members)
        {
            var facts = (JsonObject)member.Facts.DeepClone();
            facts["status"] = RestartRules.StatusOf(member.Ended, _wslWrong.Any(line => line.StartsWith(member.Name, StringComparison.Ordinal)), member.Finished);
            members[member.Name] = facts;
        }
        return new() { ["check"] = Restarts.Joined ? RestartRules.Joined : RestartRules.LimitsCheck, ["members"] = members, ["facts"] = _restartFacts.DeepClone(), ["wrong"] = Listed(_wslWrong) };
    }
}
