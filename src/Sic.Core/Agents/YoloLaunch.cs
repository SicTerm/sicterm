namespace Sic.Core.Agents;

/// <summary>
/// YOLO: an agent started with its own switch that turns every permission question off, and its sandbox with them. Only while Settings → SicTeams → Allow YOLO
/// (unrestricted) mode is on (<see cref="State.AppPreferences.AllowYoloMode"/>), and only for the session the user chose it for or a sub-agent's YOLO profile
/// (<see cref="Teams.TeamProfiles.Yolo"/>). The switches are those the agents' own --help names: Claude Code 2.1.358, Codex 0.180.0, Antigravity 1.6.4,
/// Grok 2.0.25 and OpenCode 2.6.3 (December 27, 2026).
/// </summary>
public static class YoloLaunch
{
    /// <summary>What it is called wherever it is shown.</summary>
    public const string Name = "YOLO";

    /// <summary>What Settings → SicTeams calls the switch, and a notice that names it.</summary>
    public const string SettingName = "Allow YOLO (unrestricted) mode";

    /// <summary>The words of a start that is refused because the switch is off.</summary>
    public const string OffText = "YOLO mode is off in Settings → SicTeams. Nothing was started.";

    /// <summary>
    /// The last question before a pane's process is made, asked on the worker that makes it. First <paramref name="checks"/>, which may wait (the catalog is read there); only once they
    /// are done, the YOLO switch, and with it <paramref name="begins"/>, in one moment in which the switch is not changed (<see cref="State.AppPreferences.WhileStartsStand"/>). So a
    /// switch turned off while a check waits counts, and one turned off after that moment finds the launch begun, as for a sub-agent's first start (<see cref="Teams.SpawnChoice.TryBegin"/>).
    /// </summary>
    /// <param name="needs">Whether the launch is made only while YOLO mode is on, as it was settled with its arguments (<see cref="Terminals.TerminalLaunchRequest.NeedsYolo"/>), whatever its pane says by now.</param>
    /// <param name="off">What it is refused with while the mode is off.</param>
    /// <param name="checks">Why it may not start, whatever YOLO mode is; null when it may.</param>
    /// <param name="begins">Begins the launch, and waits for nothing: null once it has, or why it may not. Null for a launch with nothing more to it: it is begun as this returns null.</param>
    /// <returns>Why nothing is started; null when the process is to be made.</returns>
    public static string? Begin(State.AppPreferences settings, bool needs, string off, Func<string?>? checks = null, Func<string?>? begins = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (checks?.Invoke() is { } refused) return refused;
        return settings.WhileStartsStand(() => needs && !settings.AllowYoloMode ? off : begins?.Invoke());
    }

    /// <summary>
    /// The agent's switch; null for a tool that has none, as a shell. Grok's and Claude Code's is a permission mode, since a launch of theirs always has exactly one. OpenCode
    /// has no sandbox and nothing wider than <c>--auto</c>.
    /// </summary>
    public static IReadOnlyList<string>? Flags(string tool) => tool switch
    {
        "claude" or "grok" => ["--permission-mode", "bypassPermissions"],
        "codex" => ["--dangerously-bypass-approvals-and-sandbox"],
        "agy" => ["--dangerously-skip-permissions"],
        "opencode" => ["--auto"],
        _ => null
    };

    /// <summary>The options that say what an agent may do unasked, or put it in a sandbox: those that stand alone, and those that take the next word.</summary>
    private static (string[] Switches, string[] Values) Conflicts(string tool) => tool switch
    {
        "claude" => (["--dangerously-skip-permissions", "--allow-dangerously-skip-permissions"], ["--permission-mode", "--permission-prompts", "--permission-prompt-tool"]),
        "codex" => (["--dangerously-bypass-approvals-and-sandbox", "--yolo", "--full-auto", "--approve-for-me", "--not-so-yolo"], ["--ask-for-approval", "-a", "--sandbox", "-s"]),
        // Its --sandbox stands alone, or has its value joined.
        "agy" => (["--dangerously-skip-permissions", "--sandbox"], ["--mode"]),
        "grok" => (["--always-approve", "--yolo", "--dangerously-skip-permissions", "--dangerously-bypass-approvals-and-sandbox"], ["--permission-mode", "--sandbox"]),
        "opencode" => (["--auto"], []),
        _ => ([], [])
    };

    /// <summary>Codex's settings that say the same, by the first word of their names (<c>-c sandbox_workspace_write.network_access=…</c>).</summary>
    private static readonly string[] CodexSettings = ["approval_policy", "approvals_reviewer", "sandbox_mode", "sandbox_workspace_write", "default_permissions", "permissions"];

    /// <summary>
    /// Whether <paramref name="arguments"/> have an option that turns an agent's questions or its sandbox off, however it is spelled, or one that may: a permission mode or sandbox SicTerm
    /// does not know as a restricted one, a settings file, one of Codex's own profiles. Every agent's such switch counts for every tool. Asked of a YOLO profile the user changed
    /// (<see cref="Teams.TeamLaunch.ChangedYolo"/>), where what is not known to be restricted is taken for unrestricted.
    /// </summary>
    internal static bool LiftsLimits(string tool, IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var word = Teams.LaunchFolder.LongForm(tool, arguments[i]);
            var next = arguments.ElementAtOrDefault(i + 1);
            // Antigravity's stands alone, or has its value joined: on by itself, and off by any value that does not plainly say on.
            if (tool == "agy" && word.Equals("--sandbox", StringComparison.OrdinalIgnoreCase) && next is not null && !next.StartsWith('-') && next is not ("true" or "1")) return true;
            if (tool == "agy" && word.StartsWith("--sandbox=", StringComparison.OrdinalIgnoreCase) && word["--sandbox=".Length..] is not ("true" or "1")) return true;
            string name; string? value;
            if (word.StartsWith("--", StringComparison.Ordinal)) (name, value) = word.IndexOf('=') is var equals and > 0 ? (word[..equals].ToLowerInvariant(), word[(equals + 1)..]) : (word.ToLowerInvariant(), next);
            // A short option takes its value attached as well.
            else if (word is ['-', _, ..]) (name, value) = word.Length > 2 ? (word[..2], word[2..].TrimStart('=')) : (word, next);
            else continue;
            if (name is "--dangerously-skip-permissions" or "--allow-dangerously-skip-permissions" or "--dangerously-bypass-approvals-and-sandbox" or "--yolo" or "--always-approve"
                or "--approve-for-me" or "--not-so-yolo" or "--settings") return true;
            if (name == "--permission-mode" && value is not ("default" or "manual" or "acceptEdits" or "auto" or "plan" or "dontAsk")) return true;
            if (tool != "codex") continue;
            if (name is "--profile" or "-p") return true;
            if (name is "--sandbox" or "-s" && !IsCodexSandbox(value)) return true;
            if (name is not ("--config" or "-c")) continue;
            var setting = (value ?? "").Split('=', 2);
            var key = setting[0].Split('.')[0].Trim().Trim('"', '\'');
            if (key == "sandbox_mode" ? !IsCodexSandbox(setting.ElementAtOrDefault(1)?.Trim().Trim('"', '\''))
                : key is "sandbox_workspace_write" or "sandbox_permissions" or "default_permissions" or "permissions" or "profile" or "profiles") return true;
        }
        return false;
    }

    private static bool IsCodexSandbox(string? value) => value is "read-only" or "workspace-write";

    /// <summary>
    /// The options of an ordinary pane's agent for a YOLO session: its switch first, then <paramref name="arguments"/>, those of Settings → Agents, without any that say otherwise,
    /// however they are spelled. Everything else is as it was given, a list of denied tools among it. What follows a <c>--</c> is no option and stays.
    /// </summary>
    /// <exception cref="ArgumentException">The tool has no such switch.</exception>
    public static string[] Apply(string tool, IReadOnlyList<string> arguments)
    {
        if (Flags(tool) is not { } flags) throw new ArgumentException("This agent has no " + Name + " mode.", nameof(tool));
        var (switches, values) = Conflicts(tool);
        var kept = new List<string>(flags);
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] == "--") { kept.AddRange(arguments.Skip(i)); break; }
            var word = Teams.LaunchFolder.LongForm(tool, arguments[i]);
            var equals = word.StartsWith("--", StringComparison.Ordinal) ? word.IndexOf('=') : -1;
            var name = equals > 0 ? word[..equals] : word;
            var joined = equals > 0;
            // A short option takes its value attached as well. -C is not -c, nor -A -a.
            if (word is ['-', not '-', _, ..] && (values.Contains(word[..2]) || tool == "codex" && word[..2] == "-c")) (name, joined) = (word[..2], true);
            var comparison = name.Length == 2 ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            if (switches.Contains(name, comparison)) continue;
            // The value goes with it, but not another option in the place of one that is missing.
            if (values.Contains(name, comparison)) { if (!joined && i + 1 < arguments.Count && !arguments[i + 1].StartsWith('-')) i++; continue; }
            if (tool == "codex" && name is "-c" or "--config")
            {
                var setting = joined ? word[(equals > 0 ? equals + 1 : 2)..].TrimStart('=') : arguments.ElementAtOrDefault(i + 1);
                if (setting is not null && CodexSettings.Contains(setting.Split('=', 2)[0].Split('.')[0].Trim().Trim('"', '\''))) { if (!joined) i++; continue; }
                kept.Add(arguments[i]);
                if (!joined && setting is not null) kept.Add(arguments[++i]);
                continue;
            }
            kept.Add(arguments[i]);
        }
        return [.. kept];
    }
}
