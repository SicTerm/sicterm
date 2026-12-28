namespace Sic.Core.Agents;

/// <summary>
/// A session id as a GUID in its one canonical form: 36 characters, hyphenated, no braces, no surrounding space, and not the
/// empty GUID. <see cref="Guid.TryParseExact(string?, string?, out Guid)"/> alone takes a value with spaces around it, which
/// would reach a command line or a path as given. Checked before an id builds a launch or a path to a session's files.
/// </summary>
public static class CanonicalGuid
{
    /// <summary>A new id in the canonical form, lower case.</summary>
    public static string New() => Guid.NewGuid().ToString("D");

    /// <summary>Whether <paramref name="id"/> is a GUID in the canonical form.</summary>
    public static bool IsValid(string? id) =>
        id is { Length: 36 } && Guid.TryParseExact(id, "D", out var parsed) && parsed != Guid.Empty && id.All(c => c is '-' or >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');
}

/// <summary>
/// What SicTerm gives a Grok launch beyond the user's options, and which of the user's options it takes. Recorded from
/// Grok 2.0.25's --help and its bundled user guide, December 19, 2026.
/// <list type="bullet">
/// <item>The session's lifecycle is SicTerm's: <c>--session-id</c> for a new session (Grok refuses an id that already has one),
/// <c>--resume</c> with that exact id for a saved one. Every other way to pick, continue, fork or move a session is refused.</item>
/// <item>The permission mode is always given, once: the interactive TUI may otherwise start in Auto. Bypass modes and
/// <c>--always-approve</c> are refused, in every spelling; a launch of YOLO's alone (<see cref="YoloLaunch"/>) has bypassPermissions, by that one name.</item>
/// <item>Only options on <see cref="Allowed"/> are taken, split (<c>--model x</c>) or joined (<c>--model=x</c>); a positional, a
/// <c>--</c> or anything unknown is refused, so an option Grok adds later is refused until it is looked at. A sub-agent takes fewer
/// (<see cref="GrokOption.Follower"/>): nothing that adds permission rules, folders, agents or system-prompt text.</item>
/// </list>
/// </summary>
public static class GrokLaunch
{
    /// <summary>The permission mode SicTerm gives when the options name none.</summary>
    public const string DefaultPermissionMode = "default";

    /// <summary>The permission mode of a YOLO launch, and of no other.</summary>
    public const string YoloPermissionMode = "bypassPermissions";

    /// <summary>The permission modes a pane may start in; bypassPermissions and dontAsk are refused.</summary>
    public static readonly IReadOnlySet<string> PermissionModes = new HashSet<string>(["default", "acceptEdits", "auto", "plan"], StringComparer.Ordinal);

    /// <summary>The permission modes a sub-agent may start in: plan mode would leave its task unanswered.</summary>
    public static readonly IReadOnlySet<string> FollowerPermissionModes = new HashSet<string>(["default", "acceptEdits", "auto"], StringComparer.Ordinal);

    /// <summary>
    /// The sandboxes a sub-agent may start in: Grok 2.0.25's built-in profiles that restrict it (workspace, devbox, read-only,
    /// strict) and older Grok's enabled. off and disabled leave it unsandboxed, and a name from the user's sandbox.toml may extend
    /// off, so neither is passed on. A pane may name any.
    /// </summary>
    public static readonly IReadOnlySet<string> FollowerSandboxes = new HashSet<string>(["workspace", "devbox", "read-only", "strict", "enabled"], StringComparer.Ordinal);

    /// <summary>
    /// Set on every Grok launch SicTerm makes. <c>GROK_SHARED_DAEMON</c> off: a shared agent host would outlive the pane, run the
    /// session outside the pane's job, and could be ended with another pane. <c>GROK_RESUME_CUT_OFF_TURN</c> off: a resume would
    /// otherwise carry on a turn that was cut off, unasked.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Always = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GROK_SHARED_DAEMON"] = "false",
        ["GROK_RESUME_CUT_OFF_TURN"] = "false"
    };

    /// <summary>
    /// Set on a Grok sub-agent's launch alone: Grok's discovery of Claude Code's, Cursor's and Codex's agents, rules, skills, MCP
    /// servers, hooks and sessions, all 18 switched off, so a sub-agent works from its brief and Grok's own configuration. A
    /// pane the user starts keeps Grok's normal discovery.
    /// </summary>
    public static IReadOnlyList<string> FollowerDiscoveryVariables { get; } =
    [
        .. from harness in new[] { "CLAUDE", "CURSOR", "CODEX" }
           from cell in new[] { "AGENTS", "RULES", "SKILLS", "MCPS", "HOOKS", "SESSIONS" }
           select "GROK_" + harness + "_" + cell + "_ENABLED"
    ];

    /// <summary>
    /// The names SicTerm's team variables had before they were SICTERM_*: nothing reads them now, but a shell or a SicTerm of that
    /// time may still hand them down, so a Grok sub-agent has them taken away with the current ones.
    /// </summary>
    public static readonly IReadOnlyList<string> LegacyTeamVariables = ["SIC_PANE", "SIC_PIPE", "SIC_TOKEN", "SIC_DATA"];

    /// <summary>The options SicTerm adds to a sub-agent's launch when they are not already given.</summary>
    public static readonly IReadOnlyList<string> FollowerFlags = ["--no-subagents", "--no-memory"];

    /// <summary>One option Grok takes from the user: its names, whether a value follows, and whether a sub-agent's profile may give it.</summary>
    public sealed record GrokOption(string[] Names, bool TakesValue, bool Follower);

    /// <summary>The options SicTerm passes on from Settings → Agents and a profile.</summary>
    public static readonly IReadOnlyList<GrokOption> Allowed =
    [
        new(["--model", "-m"], true, true),
        new(["--reasoning-effort", "--effort"], true, true),
        new(["--permission-mode"], true, true),
        new(["--sandbox"], true, true),
        new(["--tools"], true, true),
        new(["--disallowed-tools"], true, true),
        new(["--deny", "--disallowedTools"], true, true),
        new(["--no-memory"], false, true),
        new(["--no-subagents"], false, true),
        new(["--no-plan"], false, true),
        new(["--disable-web-search"], false, true),
        new(["--allow", "--allowedTools", "--allowed-tools"], true, false),
        new(["--add-dir"], true, false),
        new(["--agent"], true, false),
        new(["--agents"], true, false),
        new(["--rules"], true, false),
        new(["--debug"], false, false),
        new(["--debug-file"], true, false),
        new(["--no-alt-screen"], false, false),
        new(["--fullscreen"], false, false),
        new(["--minimal"], false, false)
    ];

    /// <summary>
    /// What is wrong with <paramref name="arguments"/> as the options a Grok pane starts with (Settings → Agents, then a sub-agent's
    /// profile), or null when SicTerm may pass them on.
    /// </summary>
    /// <param name="yolo">This one launch is YOLO's, by the user's word for it: <see cref="YoloPermissionMode"/> is then taken as well. Nothing else is.</param>
    public static string? Problem(IReadOnlyList<string> arguments, bool follower, bool yolo = false)
    {
        string? mode = null;
        string? sandbox = null;
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i] ?? "";
            if (argument == "--") return "Grok's options cannot include --: what follows it would be taken as the first message.";
            if (!argument.StartsWith('-')) return "Grok's options cannot include " + Shown(argument) + ": SicTerm gives the first message itself.";
            var equals = argument.IndexOf('=');
            var name = equals > 0 ? argument[..equals] : argument;
            var option = Allowed.FirstOrDefault(item => item.Names.Contains(name, StringComparer.Ordinal));
            if (option is null) return Refusal(name);
            if (follower && !option.Follower) return "A Grok sub-agent's options cannot include " + name + ".";
            string? value = null;
            if (option.TakesValue)
            {
                if (equals > 0) value = argument[(equals + 1)..];
                else if (i + 1 < arguments.Count) value = arguments[++i];
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith('-')) return "Grok's " + name + " needs a value.";
                if (value.Any(char.IsControl)) return "Grok's " + name + " value cannot hold control characters.";
            }
            else if (equals > 0) return "Grok's " + name + " takes no value.";
            if (name == "--permission-mode")
            {
                if (mode is not null) return "Grok's options name the permission mode more than once.";
                mode = value!;
                if (!(follower ? FollowerPermissionModes : PermissionModes).Contains(mode) && !(yolo && mode == YoloPermissionMode))
                    return "Grok's permission mode cannot be " + mode + (follower ? "; a sub-agent starts in default, acceptEdits or auto." : "; it is one of default, acceptEdits, auto or plan.");
            }
            if (name == "--sandbox")
            {
                // Named once, as the permission mode is: which of two Grok would take is not SicTerm's to guess.
                if (sandbox is not null) return "Grok's options name the sandbox more than once.";
                sandbox = value!;
                // Grok 2.0.25 calls no sandbox off; older Grok called it disabled.
                if (follower && (string.Equals(sandbox, "disabled", StringComparison.OrdinalIgnoreCase) || string.Equals(sandbox, "off", StringComparison.OrdinalIgnoreCase)))
                    return "A Grok sub-agent's sandbox cannot be disabled.";
                if (follower && !FollowerSandboxes.Contains(sandbox))
                    return "A Grok sub-agent's sandbox cannot be " + Shown(sandbox) + "; it is workspace, devbox, read-only or strict.";
            }
        }
        return null;
    }

    /// <summary>The permission mode <paramref name="arguments"/> name, or null; <see cref="Problem"/> has passed them.</summary>
    public static string? PermissionMode(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] == "--permission-mode" && i + 1 < arguments.Count) return arguments[i + 1];
            if (arguments[i].StartsWith("--permission-mode=", StringComparison.Ordinal)) return arguments[i]["--permission-mode=".Length..];
        }
        return null;
    }

    /// <summary>Why an option not on <see cref="Allowed"/> is refused, naming the ones refused for a reason of their own.</summary>
    private static string Refusal(string name) => name switch
    {
        "--session-id" or "-s" or "--resume" or "-r" or "--continue" or "-c" or "--fork" or "--fork-session" =>
            "Grok's options cannot include " + name + ": SicTerm picks the session itself.",
        "--worktree" or "-w" or "--worktree-ref" or "--ref" or "--restore-code" or "--cwd" =>
            "Grok's options cannot include " + name + ": SicTerm starts Grok in the pane's folder.",
        "--always-approve" or "--yolo" or "--dangerously-skip-permissions" or "--dangerously-bypass-approvals-and-sandbox" =>
            "Grok's options cannot include " + name + ": SicTerm does not start Grok with every action approved.",
        "--single" or "-p" or "--prompt-file" or "--prompt-json" or "--json-schema" or "--output-format" or "--include-partial-messages" or "--memory-flush" or "--max-turns" =>
            "Grok's options cannot include " + name + ": SicTerm starts Grok's interactive session.",
        "--system-prompt" or "--system-prompt-file" or "--system-prompt-override" or "--verbatim" =>
            "Grok's options cannot include " + name + ".",
        "--leader-socket" or "--leader" or "--no-leader" =>
            "Grok's options cannot include " + name + ": SicTerm runs each Grok session in its own pane.",
        _ => "Grok's options cannot include " + name + ": SicTerm passes on only the options it knows."
    };

    private static string Shown(string argument) => argument.Length <= 40 ? "\"" + argument + "\"" : "\"" + argument[..40] + "…\"";
}
