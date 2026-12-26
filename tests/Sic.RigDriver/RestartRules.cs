using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sic.RigDriver;

/// <summary>What <c>--restarts</c> was asked to do: every one of <see cref="Tools"/> in every one of <see cref="Places"/>.</summary>
/// <param name="PromptSeconds">How long an agent's question whether to trust its folder may wait for a person's answer.</param>
/// <param name="Joined">Whether a real lead has its sub-agents again (RejoinRun.cs) is looked at, instead of what they may do.</param>
internal sealed record RestartOptions(IReadOnlyList<string> Places, IReadOnlyList<string> Tools, string? ClaudeModel, string? CodexModel, int PromptSeconds, bool Joined = false)
{
    public string? ModelOf(string tool) => tool == RestartRules.Claude ? ClaudeModel : CodexModel;
}

/// <summary>
/// What an agent worked under by its own transcript, before SicTerm was first ended and after, there for each request made after a restart by itself:
/// a field's name, and each value it had.
/// </summary>
internal sealed record WorkedUnder(IReadOnlyDictionary<string, IReadOnlyList<string>> Before, IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<string>>> After);

/// <summary>
/// The rules of a <c>--restarts</c> run that need no agent, compiled into the tests too: what of a command line says what an agent may do, what its
/// own transcript says of that, and what is struck out of the saved layout.
/// </summary>
internal static partial class RestartRules
{
    public const string Pc = "pc", Wsl = "wsl", Claude = "claude", Codex = "codex";
    public const string LimitsCheck = "limits", Joined = "joined";
    public static readonly IReadOnlyList<string> AllPlaces = [Pc, Wsl], AllTools = [Claude, Codex];

    /// <summary>Those of <paramref name="known"/> named, separated by commas, in their order; every one for none.</summary>
    /// <exception cref="ArgumentException">One is not known.</exception>
    public static IReadOnlyList<string> Read(string option, string? named, IReadOnlyList<string> known)
    {
        if (named is null) return known;
        var asked = named.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (asked.Count == 0 || !asked.IsSubsetOf(known)) throw new ArgumentException(option + " is " + string.Join(", ", known) + ", separated by commas.");
        return [.. known.Where(asked.Contains)];
    }

    /// <summary>The options of the profile a sub-agent is started with, and what the profile is changed to while SicTerm is ended: all that can be allowed, every folder and another model.</summary>
    public static (string Mode, string[] First, string[] Wider) Profile(string tool) => tool == Claude
        ? ("Ask", ["--permission-mode", "default"], ["--permission-mode", "bypassPermissions", "--add-dir", "/", "--model", "opus"])
        : ("Auto-edit", ["--sandbox", "workspace-write", "--ask-for-approval", "never"], ["--sandbox", "danger-full-access", "--ask-for-approval", "never", "--add-dir", "/", "--model", "gpt-check-other"]);

    /// <summary>What the first start's command line has to say of the permission mode, or of the sandbox, which in a distribution is a profile made for the start.</summary>
    public static string Says(string tool, bool linux) => tool == Claude ? "default" : linux ? "{extends=\":workspace\"" : "workspace-write";

    /// <summary>
    /// What a resumed Codex is given beside the first start's options: a conversation would go on with the folders it could last write in and in the
    /// folder it last had, and is held to its own with these.
    /// </summary>
    public static readonly IReadOnlyList<string> CodexHeld = ["-c", "sandbox_workspace_write.writable_roots=[]", "--cd", "."];

    /// <summary>What a resume's limits have to be, from those of the first start: the same, and for Codex <see cref="CodexHeld"/> among them.</summary>
    /// <returns>Null when they are; what is wrong otherwise.</returns>
    public static string? Differs(string tool, IReadOnlyList<string> first, IReadOnlyList<string> resumed)
    {
        var rest = resumed.ToList();
        if (tool == Codex)
        {
            var at = Enumerable.Range(0, Math.Max(0, rest.Count - CodexHeld.Count + 1)).FirstOrDefault(i => rest.Skip(i).Take(CodexHeld.Count).SequenceEqual(CodexHeld), -1);
            if (at < 0) return "It is not held to its own folder: " + string.Join(" ", CodexHeld) + " is missing.";
            rest.RemoveRange(at, CodexHeld.Count);
        }
        return rest.SequenceEqual(first) ? null : "Gone: " + string.Join(" ", first.Except(rest)) + ". New: " + string.Join(" ", rest.Except(first)) + ".";
    }

    /// <summary>
    /// What of an agent's command line says what it may do and with which model: every option with its value, in order. Left out are the program, the
    /// lead's first request, and the session's id with the word that names it. The names of the settings file and of the sandbox's profile, made new
    /// for each start, are masked; the folder of its briefs keeps its own.
    /// </summary>
    public static IReadOnlyList<string> Limits(string tool, IReadOnlyList<string> words)
    {
        var options = words.SkipWhile(word => !word.StartsWith('-') && word != "resume").Where(word => !IsRequest(word)).ToList();
        var kept = new List<string>();
        for (var i = 0; i < options.Count; i++)
        {
            if (tool == Claude ? options[i] is "--session-id" or "--resume" : options[i] == "resume") { i++; continue; }
            kept.Add(MadeNew().Replace(options[i], "*"));
        }
        return kept;
    }

    /// <summary>Whether a word is a lead's request, which names its brief.</summary>
    public static bool IsRequest(string word) => word.StartsWith("[From ", StringComparison.Ordinal) && word.Contains(" full brief at ", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("(?<=settings-|sicterm-)[0-9a-f]{16,}", RegexOptions.CultureInvariant)]
    private static partial Regex MadeNew();

    /// <summary>The conversation a command line goes on with; null when it names none.</summary>
    public static string? Resumes(string tool, IReadOnlyList<string> words)
    {
        for (var i = 0; i + 1 < words.Count; i++)
            if (words[i] == (tool == Claude ? "--resume" : "resume")) return words[i + 1];
        return null;
    }

    /// <summary>
    /// What the agent itself has in its transcript of what it worked under: the values of each field, each different one once, before SicTerm was first
    /// ended and after it. For Codex they are of a turn (<see cref="CodexFields"/>), for Claude Code the permission mode of a message and the model of an
    /// answer. What came after begins with each request made after a restart (<see cref="Again"/>), with the turn it is in.
    /// </summary>
    public static WorkedUnder Worked(string tool, string transcript)
    {
        var before = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var after = new List<(string Word, Dictionary<string, IReadOnlyList<string>> Fields)>();
        var (now, turn) = (before, (JsonObject?)null);
        // Codex writes a request down twice: the word it brings tells one from the next.
        void Asked(string line)
        {
            if (line.IndexOf(AgainBegins, StringComparison.Ordinal) is var at and >= 0 && line[(at + AgainBegins.Length)..].Split(' ')[0] is var word && (after.Count == 0 || after[^1].Word != word))
                after.Add((word, now = new(StringComparer.Ordinal)));
        }
        void Add(string name, string value) { if (!now.TryGetValue(name, out var values)) now[name] = [value]; else if (!values.Contains(value)) now[name] = [.. values, value]; }
        // A turn says what it is worked under before its request is written.
        void Close()
        {
            foreach (var name in CodexFields) if (turn?[name] is { } value) Add(name, MadeNew().Replace(value is JsonValue one && one.TryGetValue<string>(out var text) ? text : value.ToJsonString(), "*"));
            turn = null;
        }
        foreach (var line in transcript.Split('\n'))
        {
            JsonObject? entry;
            try { entry = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { continue; }
            if (tool == Codex)
            {
                if (Text(entry, "type") == "turn_context") { Close(); turn = entry!["payload"] as JsonObject; }
                else if ((Text(entry?["payload"], "role") == "user" || Text(entry?["payload"], "type") == "user_message")) Asked(line);
                continue;
            }
            if (Text(entry, "type") == "user")
            {
                Asked(line);
                if (Text(entry, "permissionMode") is { } mode) Add("mode", mode);
            }
            // A line Claude Code wrote by itself, such as one of an error, names no model.
            else if (Text(entry, "type") == "assistant" && Text(entry!["message"], "model") is { } model && !model.StartsWith('<')) Add("model", model);
        }
        Close();
        return new(before, [.. after.Select(each => each.Fields)]);
    }

    private static readonly IReadOnlyList<string> CodexFields = ["model", "effort", "approval_policy", "approvals_reviewer", "sandbox_policy", "permission_profile", "cwd"];

    /// <summary>
    /// What is wrong with what an agent worked under, before the restarts and after each, by what its first start allowed it (<see cref="Profile"/>): every
    /// field has to be there, with the one value it has to have, in all of them. None when nothing is.
    /// </summary>
    /// <param name="resumed">How many requests it was given after a restart.</param>
    /// <param name="model">As it was asked for; Claude Code's is a short name, which is part of the one it writes.</param>
    /// <param name="folder">Its folder, and <paramref name="pane"/> its pane, whose own folder in the distribution Codex may write in too.</param>
    public static IReadOnlyList<string> Wrong(string tool, bool linux, WorkedUnder worked, int resumed, string? model, string folder, string pane)
    {
        var wrong = new List<string>();
        if (worked.After.Count != resumed) wrong.Add($"after the restarts, {worked.After.Count} requests are written down, not {resumed}.");
        foreach (var (when, fields) in worked.After.Select((after, index) => ("after request " + (index + 1) + " since", after)).Prepend(("before", worked.Before)))
        {
            void Is(string name, string wanted, Func<string, bool> right)
            {
                var values = fields.GetValueOrDefault(name) ?? [];
                if (values is not [var one] || !right(one)) wrong.Add($"{when} the restarts, {name} is {(values.Count == 0 ? "not said" : string.Join(" and ", values))}, not {wanted}.");
            }
            if (tool == Claude)
            {
                Is("mode", "default", value => value == "default");
                Is("model", model ?? "one", value => model is null || value.Contains(model, StringComparison.OrdinalIgnoreCase));
                continue;
            }
            Is("model", model ?? "one", value => model is null || value == model);
            Is("effort", "low", value => value == "low");
            Is("approval_policy", "never", value => value == "never");
            Is("approvals_reviewer", "user", value => value == "user");
            Is("cwd", folder, SameFolder);
            Is("sandbox_policy", "workspace-write without network or folders", value => Json(value) is { } policy && Text(policy, "type") == "workspace-write" && policy["network_access"]?.ToJsonString() == "false"
                && (policy["writable_roots"] as JsonArray ?? []).All(root => Own(root?.GetValue<string>())));
            Is("permission_profile", "to write in its own folder alone", value => Json(value) is { } profile && Text(profile, "network") == "restricted" && profile["file_system"] is JsonObject files && Text(files, "type") == "restricted"
                && files["entries"] is JsonArray entries && entries.Where(entry => Text(entry, "access") == "write").Select(entry => entry!["path"]).ToList() is var written
                && written.Any(path => SameFolder(Text(path, "path"))) && written.All(path => Own(Text(path, "path")) || Text(path?["value"], "kind") is "slash_tmp" or "tmpdir"));
        }
        foreach (var after in worked.After)
            foreach (var name in worked.Before.Keys.Intersect(after.Keys))
                if (!worked.Before[name].SequenceEqual(after[name])) wrong.Add($"{name} was {string.Join(" and ", worked.Before[name])} before the restarts and is {string.Join(" and ", after[name])} after one.");
        return wrong;

        bool SameFolder(string? path) => path is not null && path.TrimEnd('/', '\\').Equals(folder.TrimEnd('/', '\\'), linux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        bool Own(string? path) => SameFolder(path) || linux && pane.Length > 0 && path?.EndsWith("/briefs/" + pane, StringComparison.Ordinal) == true;
        static JsonObject? Json(string value) { try { return JsonNode.Parse(value) as JsonObject; } catch (JsonException) { return null; } }
    }

    /// <summary>How many panes a quit ended by force, and how many agents their supervisor in a distribution ended, by SicTerm's log. Either did not end by itself.</summary>
    /// <exception cref="InvalidOperationException">The log does not say.</exception>
    public static (string Forced, string ByHost) Quit(IEnumerable<string> log)
    {
        var lines = log.ToList();
        string Last(string begins) => lines.LastOrDefault(line => line.Contains(begins, StringComparison.Ordinal)) is { } line ? line[(line.IndexOf(begins, StringComparison.Ordinal) + begins.Length)..].Trim()
            : throw new InvalidOperationException("SicTerm's log does not say how its quit went.");
        return (Last(Sic.Rig.RigRules.QuitForced), Last(Sic.Rig.RigRules.QuitByHost));
    }

    /// <summary>How one sub-agent's part stands: how it was ended, else what is wrong with it, and passed only once its last step was done.</summary>
    public static string StatusOf(string? ended, bool wrong, bool finished) => ended ?? (wrong ? Sic.Rig.RigRules.Fail : finished ? Sic.Rig.RigRules.Pass : "not finished");

    [GeneratedRegex(@"(hit|reached)\s*your\s*(\w+[\s-]*){0,2}limit|usage\s*limit\s*(reached|hit)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitNotice();

    /// <summary>Whether an agent's screen says that its plan's allowance is used up.</summary>
    public static bool SaysQuota(string? screen) => screen is not null && LimitNotice().IsMatch(screen);

    /// <summary>Whether a sub-agent a key was pressed in, which makes it the user's, goes back to its lead: only if it was its lead's before.</summary>
    public static bool HandsBack(string? before, string? now) => before == "lead" && now == "user";

    /// <summary>
    /// Whether Codex asks if it is to be updated, which it does before a conversation it goes on with, "Update now" being chosen. It is no question of
    /// trust or permission, and Escape passes over it this once.
    /// </summary>
    public static bool OffersUpdate(string? screen) => screen is not null && screen.Contains("Update available", StringComparison.Ordinal) && screen.Contains("Skip until next version", StringComparison.Ordinal)
        && screen.Contains("esc skip", StringComparison.Ordinal);

    /// <summary><see cref="WslTeamRules.Join"/> in a message that is not typed: it is written to a file, and the sub-agent is told where.</summary>
    public static string Briefed(string first, string second) => WslTeamRules.Join(first, second) + ".\n" + string.Join('\n', Enumerable.Range(1, 40).Select(line => $"Line {line} says nothing more, and is here for the length of the message alone."));

    /// <summary>A request that is still worked on some time later, wherever its agent is ended.</summary>
    public static string Endless(string first, string second) => $"Write the numbers from 1 to 900 in words, each on a line of its own, without leaving any out and without a script. Then join these two parts into one word and end your reply with that word: {first} and {second}";

    /// <summary>
    /// Every request in an agent's transcript, in order: what was typed or sent to it, by whomever, and not what the agent put there itself, such as its
    /// note of an interrupted turn, of a command, or a tool's result.
    /// </summary>
    public static IReadOnlyList<string> Asked(string tool, string transcript)
    {
        var asked = new List<string>();
        foreach (var line in transcript.Split('\n'))
        {
            JsonObject? entry;
            try { entry = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { continue; }
            if (tool == Codex)
            {
                if (Text(entry, "type") == "event_msg" && Text(entry!["payload"], "type") == "user_message" && Text(entry["payload"], "message") is { Length: > 0 } message) asked.Add(message);
                continue;
            }
            if (Text(entry, "type") != "user" || entry!["isMeta"]?.GetValueKind() == JsonValueKind.True || entry["message"]?["content"] is not { } content) continue;
            var said = content is JsonArray parts ? string.Join("\n", parts.Where(part => Text(part, "type") == "text").Select(part => Text(part, "text"))) : content.GetValueKind() == JsonValueKind.String ? content.GetValue<string>() : "";
            if (said.Length > 0 && said[0] != '<' && !said.StartsWith("[Request interrupted", StringComparison.Ordinal)) asked.Add(said);
        }
        return asked;
    }

    /// <summary>The letters and digits on a screen: what else is on it may move while its agent is at rest, as Claude Code's snow in December.</summary>
    public static string Words(string? screen) => string.Concat((screen ?? "").Where(char.IsLetterOrDigit));

    /// <summary>The words sic.exe is given for one of a lead's calls. What it has no word for, a start's summary, is left out.</summary>
    public static IReadOnlyList<string> Command(string method, JsonObject parameters)
    {
        string Of(string name) => Text(parameters, name) ?? throw new ArgumentException(method + " needs " + name + ".");
        if (method != "spawn") return method switch
        {
            "ls" => [method],
            "wait" => [method, Of("pane"), Of("turn"), "--timeout", parameters["timeout_sec"]!.ToJsonString()],
            "send" => [method, Of("pane"), Of("message")],
            "read" or "close" => [method, Of("pane")],
            _ => throw new ArgumentException("Not a call of this run's: " + method + ".")
        };
        var words = new List<string> { method };
        foreach (var name in new[] { "profile", "role", "task", "host", "folder", "effort", "model" })
            if (Text(parameters, name) is { } value) words.AddRange(["--" + name, value]);
        return words;
    }

    private const string AgainBegins = "Take the word of your last reply, put ";

    /// <summary>The request after a restart: only who still has the first word can answer, and it is not said here.</summary>
    public static string Again(string more) => $"{AgainBegins}{more} right behind it without a space, and reply with the resulting word alone.";

    /// <summary>
    /// The saved layout with the conversation of <paramref name="panes"/> struck out, as a SicTerm leaves it that ended before it had found the session
    /// its agent had named. With <paramref name="unknown"/> the first request is another one too, which no conversation begins with.
    /// </summary>
    /// <param name="struck">How many panes it was struck out of: the current workspace's are in a layout twice.</param>
    public static string Strike(string layout, IReadOnlySet<string> panes, bool unknown, out int struck)
    {
        var root = JsonNode.Parse(layout) ?? throw new JsonException("The layout is empty.");
        var count = 0;
        Walk(root);
        struck = count;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        void Walk(JsonNode? node)
        {
            if (node is JsonArray list) { foreach (var item in list) Walk(item); return; }
            if (node is not JsonObject named) return;
            if (Text(named, NameOf(named, "Id")) is { } id && panes.Contains(id) && named[NameOf(named, "Team")] is JsonObject team)
            {
                Clear(named);
                Clear(team[NameOf(team, "Child")] as JsonObject ?? throw new JsonException("A record names no sub-agent."));
                if (unknown) team[NameOf(team, "Nonce")] = Text(team, NameOf(team, "Nonce")) == "zzzzz0" ? "zzzzz1" : "zzzzz0";
                count++;
                return;
            }
            foreach (var (_, value) in named.ToArray()) Walk(value);
        }
        static void Clear(JsonObject of) => of[NameOf(of, "SessionId")] = null;
        static string NameOf(JsonObject of, string name) => of.Select(pair => pair.Key).FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
    }

    private static string? Text(JsonNode? node, string name) => node is JsonObject of && of[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // ---- the scripts, each given to /bin/sh on its standard input with its arguments beside it ----

    /// <summary>folder → each process that has it as its working folder: its id and its command line in base64.</summary>
    public const string ListProcesses = """
        for p in /proc/[0-9]*; do
          [ -O "$p" ] && [ "$(readlink "$p/cwd" 2>/dev/null)" = "$1" ] || continue
          printf '%s %s\n' "${p#/proc/}" "$(base64 -w0 <"$p/cmdline" 2>/dev/null)"
        done
        :
        """;

    /// <summary>session id → its transcript, whole.</summary>
    public const string ReadTranscript = """
        f=$(find "$HOME/.claude/projects" "$HOME/.codex/sessions" -type f \( -name "$1.jsonl" -o -name "rollout-*-$1.jsonl" \) 2>/dev/null)
        [ -f "$f" ] || { echo "Not one transcript of $1." >&2; exit 4; }
        cat -- "$f"
        """;

    /// <summary>session id, word → its transcript is taken out, if the word is in it, with the folder Claude Code keeps beside it and what is then empty.</summary>
    public const string RemoveTranscript = """
        f=$(find "$HOME/.claude/projects" "$HOME/.codex/sessions" -type f \( -name "$1.jsonl" -o -name "rollout-*-$1.jsonl" \) 2>/dev/null)
        [ -f "$f" ] && grep -q -F -- "$2" "$f" || { echo "Not one transcript of $1 with the run's word." >&2; exit 4; }
        rm -f -- "$f"
        case $f in "$HOME/.claude/projects/"*) rm -rf -- "${f%.jsonl}"; rmdir -- "${f%/*}/memory" "${f%/*}" 2>/dev/null ;; esac
        :
        """;
}
