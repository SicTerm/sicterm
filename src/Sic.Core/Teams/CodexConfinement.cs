using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sic.Core.Teams;

/// <summary>
/// A Codex sub-agent's sandbox on a Linux host. Codex's own <c>--sandbox read-only</c> and <c>workspace-write</c> let every file of the user's be
/// read, and the briefs of every sub-agent are the user's files. So the sub-agent is started under a permission profile that is the same mode with
/// the briefs' folder taken away, but for its own pane's briefs, which it reads and cannot write. Codex takes a permission profile only in place of
/// <c>--sandbox</c>, never beside it, so the option is taken out; and an option this cannot be put together with refuses the start.
/// </summary>
/// <remarks>
/// In one place it is wider than the mode, in either: the sub-agent may write in its own pane's folder, beside the folder <c>in</c> its briefs are in.
/// On Linux, Codex opens nothing again below a folder that is denied unless it may be written in, and what may only be read below that. So the pane's
/// folder is given to be written in and <c>in</c> to be read. SicTerm keeps nothing in the pane's folder but <c>in</c>, takes nothing from it, and
/// removes what is there with the briefs (<see cref="Bridges.LinuxTaskFiles"/>); no other sub-agent in this sandbox can see it.
/// <para>
/// Codex also tells the model which folders the profile denies, and a model told that of the briefs' folder does not try to open its own brief in it.
/// So the path it is given is that of a link outside, in the folder <c>tasks</c>, which leads to its <c>in</c>. The link opens nothing: the sandbox
/// judges where it leads, and another pane's leads nowhere. It cannot be changed from the sandbox, and is looked at again with each brief.
/// </para>
/// <para>
/// All of this goes by paths, so it holds only while the sub-agent cannot rename a folder on the way to SicTerm's own. One that may write is therefore not
/// started in a folder around it, as the user's home, nor in one of SicTerm's own but a worktree (<see cref="Bridges.HostSandbox"/>); one that only reads is.
/// </para>
/// </remarks>
public static partial class CodexConfinement
{
    public const string ReadOnly = "read-only", WorkspaceWrite = "workspace-write";

    /// <summary>
    /// The word for the one sub-agent that has none of this: SicTerm's own Codex · YOLO, while YOLO mode is on. It reads and writes what the user can, every brief among it. It is no
    /// mode (<see cref="IsMode"/>), so whatever gives a sandbox its options refuses it, as a helper of an earlier SicTerm does.
    /// </summary>
    public const string Unconfined = "unconfined";

    /// <summary>
    /// The profile's name, new each time. Codex puts the tables of one name in all of its settings files together, a trusted repository's among
    /// them, so under a name known beforehand such a file could add to what the sub-agent may do.
    /// </summary>
    private static string NewName() => "sicterm-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static bool IsMode(string? mode) => mode is ReadOnly or WorkspaceWrite;

    /// <summary>The settings, by the first word of their names, that say what a session may read, write or run.</summary>
    private static readonly HashSet<string> Decisive = new(StringComparer.Ordinal) { "sandbox_mode", "sandbox_workspace_write", "default_permissions", "permissions", "profile", "profiles", "sandbox_permissions" };
    private static readonly HashSet<string> Wider = new(StringComparer.Ordinal) { "--dangerously-bypass-approvals-and-sandbox", "--yolo", "--full-auto", "--approve-for-me", "--not-so-yolo", "--add-dir", "--profile", "-p" };

    /// <summary>
    /// The sandbox <paramref name="agent"/>'s and <paramref name="profile"/>'s options ask for together, and both without it.
    /// <paramref name="agent"/>'s are those a sub-agent keeps (<see cref="TeamLaunch.CheckFollowerOptions"/>).
    /// </summary>
    /// <exception cref="TeamRefusal">They ask for none, for two, for one that shuts nothing off, or for something else that decides it.</exception>
    public static (string Mode, string[] Agent, string[] Profile) Take(IReadOnlyList<string> agent, IReadOnlyList<string> profile)
    {
        var modes = new List<string>();
        var (own, asked) = (Without(agent, modes), Without(profile, modes));
        if (modes.Distinct(StringComparer.Ordinal).ToList() is not [var mode] || !IsMode(mode)) throw Refused("a profile with --sandbox read-only or --sandbox workspace-write");
        return (mode, own, asked);
    }

    private static string[] Without(IReadOnlyList<string> arguments, List<string> modes)
    {
        var kept = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            var word = arguments[i];
            var (name, value) = Split(word);
            if (Wider.Contains(name)) throw Refused("a profile without " + name);
            if (name is not ("--sandbox" or "-s" or "--config" or "-c")) { kept.Add(word); continue; }
            var joined = value is not null;
            value ??= i + 1 < arguments.Count ? arguments[++i] : throw Refused("a profile without a bare " + name);
            if (name is "--sandbox" or "-s") { modes.Add(value); continue; }
            var setting = value.Split('=', 2)[0].Trim();
            if (Decisive.Contains(setting.Split('.')[0].Trim().Trim('"', '\''))) throw Refused("a profile without -c " + setting);
            kept.Add(word);
            if (!joined) kept.Add(value);
        }
        return [.. kept];
    }

    /// <summary>The setting that says who Codex's questions go to, and what it is for a sub-agent: the user, as the approval says, and no reviewer agent.</summary>
    private const string Reviewer = "approvals_reviewer";
    private const string ToUser = Reviewer + "=\"user\"";

    /// <summary>Codex's switches that send its questions to a reviewer agent. They are never kept of the agent's own options.</summary>
    private static readonly string[] ReviewerSwitches = ["--approve-for-me", "--not-so-yolo"];

    /// <summary>
    /// Refuses options that say who Codex's questions go to. Given the agent's as they are in Settings, before a sub-agent's are taken from them.
    /// What is set for one of Codex's apps or tools by another name is not looked for.
    /// </summary>
    /// <param name="switches">Whether <see cref="ReviewerSwitches"/> are refused as well, as in a profile.</param>
    /// <param name="asStarted">Whether SicTerm's own <see cref="ToUser"/> is among them.</param>
    /// <exception cref="TeamRefusal">They do.</exception>
    public static void RefuseReviewer(IReadOnlyList<string> arguments, bool switches = false, bool asStarted = false)
    {
        if (switches && arguments.Select(word => Split(word).Name).FirstOrDefault(ReviewerSwitches.Contains) is { } reviewed)
            throw new TeamRefusal(TeamRefusal.ToolUnsupported, "A Codex sub-agent asks the user for approval, so its options cannot have " + reviewed + ". No sub-agent was started.");
        // Wherever in the setting it is: a table of settings can hold it as well.
        if (Pairs(arguments).Any(pair => pair.Name is "--config" or "-c" && pair.Value?.Contains(Reviewer, StringComparison.Ordinal) == true && !(asStarted && pair.Value == ToUser)))
            throw new TeamRefusal(TeamRefusal.ToolUnsupported, "A Codex sub-agent asks the user for approval, so its options cannot set " + Reviewer + ". No sub-agent was started.");
    }

    /// <summary>
    /// The setting that keeps Codex from asking, near a usage limit, whether to go on with a cheaper model. It asks as a turn ends and reports that turn
    /// done all the same, so a lead's next message would be typed into the question and answer it.
    /// </summary>
    private const string NoCheaperModelQuestion = "notice.hide_rate_limit_model_nudge=true";

    /// <summary>
    /// What a Codex sub-agent is started with after its own options, on any host. Its questions go to the user, whatever a settings file or its
    /// conversation says, and it does not ask about a cheaper model (<see cref="NoCheaperModelQuestion"/>). A conversation gone on with keeps the
    /// folders it could write in when it was last used, unless it is given a list: the empty one leaves the folder it is started in and those of its
    /// options, and takes the place of any list in the user's settings file.
    /// </summary>
    /// <param name="restoring">It is started again in its pane, whether or not there is a conversation to go on with.</param>
    internal static IEnumerable<string> FollowerOptions(IReadOnlyList<string> given, bool restoring)
    {
        if (!given.Contains(ToUser)) foreach (var word in (string[])["-c", ToUser]) yield return word;
        foreach (var word in (string[])["-c", NoCheaperModelQuestion]) yield return word;
        if (restoring && !Pairs(given).Any(pair => pair.Name is "--config" or "-c" && GivesFolders(pair.Value)))
            foreach (var word in (string[])["-c", Folders + "=[]"]) yield return word;
    }

    /// <summary>The setting that lists the folders a session may write in beside its own.</summary>
    private const string Folders = "sandbox_workspace_write.writable_roots";

    [GeneratedRegex("""[{,]\s*(?<quote>["']?)writable_roots\k<quote>\s*=""", RegexOptions.CultureInvariant)]
    private static partial Regex FoldersInTable();

    /// <summary>Whether a <c>-c</c> sets <see cref="Folders"/>, by its own name or in the table it is in. Another setting may well have the name in its value.</summary>
    private static bool GivesFolders(string? setting) => setting?.Split('=', 2) is [var key, var given]
        && (key.Trim() == Folders || key.Trim() == Folders.Split('.')[0] && FoldersInTable().IsMatch(given));

    /// <summary>
    /// The option among <paramref name="arguments"/> that has Codex take its settings from one of the user's own Codex profiles; null when none does.
    /// Such a profile can say anything of the sandbox and the approvals, and SicTerm does not read it.
    /// </summary>
    internal static string? ProfileOption(IReadOnlyList<string> arguments) =>
        arguments.Select(word => Split(word).Name).FirstOrDefault(name => name is "--profile" or "-p")
        ?? (Pairs(arguments).Any(pair => pair.Name is "--config" or "-c" && pair.Value?.Split('=', 2)[0].Trim() == "profile") ? "-c profile" : null);

    /// <summary>
    /// Whether options name both the sandbox and when Codex asks. Resuming, Codex takes whichever is not named from what the conversation was last set to.
    /// </summary>
    internal static bool NamesItsLimits(IReadOnlyList<string> arguments)
    {
        // Each of these sets both.
        if (arguments.Any(word => word is "--dangerously-bypass-approvals-and-sandbox" or "--yolo" or "--approve-for-me" or "--not-so-yolo")) return true;
        var settings = Pairs(arguments).Where(pair => pair.Name is "--config" or "-c").Select(pair => pair.Value?.Split('=', 2)[0].Trim()).ToList();
        return (settings.Contains("sandbox_mode") || Pairs(arguments).Any(pair => pair.Name is "--sandbox" or "-s"))
            && (settings.Contains("approval_policy") || arguments.Any(word => word is "--ask-for-approval" || word.StartsWith("--ask-for-approval=", StringComparison.Ordinal) || word.StartsWith("-a", StringComparison.Ordinal)));
    }

    /// <summary>Of a start's options, those <c>codex sandbox</c> takes as well, as they were given and in their order: a trial without them could be of another sandbox than the start's.</summary>
    public static string[] ForTrial(IReadOnlyList<string> arguments) =>
        [.. Pairs(arguments).Where(pair => pair.Name is "--config" or "-c" or "--enable" or "--disable").SelectMany(pair => pair.Words)];

    /// <summary>The options with a value among <paramref name="arguments"/> that matter here, each with the one or two words it was given in.</summary>
    private static IEnumerable<(string Name, string? Value, string[] Words)> Pairs(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var word = arguments[i];
            var (name, value) = Split(word);
            if (name is not ("--config" or "-c" or "--enable" or "--disable" or "--sandbox" or "-s")) continue;
            if (value is not null) yield return (name, value, [word]);
            else if (i + 1 < arguments.Count) yield return (name, arguments[++i], [word, arguments[i]]);
            else yield return (name, null, [word]);
        }
    }

    [GeneratedRegex("""^\s*(?:(?<table>\[\[?[^\[\],]+\]\]?\s*(?:#.*)?$)|(?<mode>(?<quote>["']?)sandbox_mode\k<quote>\s*=))""", RegexOptions.CultureInvariant)]
    private static partial Regex ModeOrTable();

    /// <summary>
    /// Whether a settings file of Codex's gives <c>sandbox_mode</c>. Codex then runs by its older sandbox settings and leaves permission profiles out,
    /// whichever of its files says it. Only the settings before the first table count: in one, the name is another setting's. This says why a trial
    /// failed, and no more: a file the trial does not speak for is held to <see cref="NamesSandboxMode"/>.
    /// </summary>
    public static bool SetsSandboxMode(string? toml) =>
        toml?.Split('\n').Select(line => ModeOrTable().Match(line.TrimEnd('\r'))).FirstOrDefault(match => match.Success)?.Groups["mode"].Success == true;

    [GeneratedRegex("""^(?!\s*#).*?(?<![\w-])sandbox_mode["']?\s*=""", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ModeAnywhere();

    [GeneratedRegex("""\\(?:u([0-9A-Fa-f]{4})|U0000([0-9A-Fa-f]{4})|x([0-9A-Fa-f]{2}))""", RegexOptions.CultureInvariant)]
    private static partial Regex Escaped();

    /// <summary>
    /// Whether any line of a settings file gives <c>sandbox_mode</c>, in a table, a text or wherever else it is, however the name is written. For a
    /// repository's file, which nothing but this look speaks for: one that only seems to give it is refused too.
    /// </summary>
    public static bool NamesSandboxMode(string toml) =>
        ModeAnywhere().IsMatch(Escaped().Replace(toml, match => ((char)Convert.ToInt32(match.Groups[1].Value + match.Groups[2].Value + match.Groups[3].Value, 16)).ToString()));

    private static (string Name, string? Value) Split(string word)
    {
        if (word.StartsWith("--", StringComparison.Ordinal)) return word.IndexOf('=') is > 0 and var equals ? (word[..equals], word[(equals + 1)..]) : (word, null);
        // Short options take their value attached as well. -C is not -c.
        return word.Length > 2 && word[0] == '-' && word[1] is 's' or 'c' or 'p' ? (word[..2], word[2..].TrimStart('=')) : (word, null);
    }

    private static TeamRefusal Refused(string needs) => new(TeamRefusal.ToolUnsupported, "A Codex sub-agent in WSL needs " + needs + ". No sub-agent was started.");

    /// <summary>
    /// The options that put a session under <paramref name="mode"/> without the briefs of any pane but <paramref name="pane"/>. The profile is one
    /// inline table, since the name of a setting given with <c>-c</c> is cut at its every dot, and a folder's path has some. What Codex asks goes to
    /// the user, whatever the user's or a repository's settings say.
    /// </summary>
    /// <param name="briefs">The folder the panes' brief folders are in, as the host writes it, no link on the way to it.</param>
    public static string[] Options(string mode, string briefs, string pane)
    {
        if (!IsMode(mode)) throw new ArgumentException("Not a sandbox of Codex's.", nameof(mode));
        var name = NewName();
        var profile = new StringBuilder("permissions.").Append(name).Append("={extends=\"").Append(mode == ReadOnly ? ":read-only" : ":workspace").Append("\",filesystem={")
            .Append(Quote(briefs)).Append("=\"deny\",").Append(Quote(briefs + "/" + pane)).Append("=\"write\",")
            .Append(Quote(Bridges.LinuxTaskFiles.FolderOf(briefs, pane))).Append("=\"read\"}}");
        return ["-c", ToUser, "-c", "default_permissions=\"" + name + "\"", "-c", profile.ToString()];
    }

    /// <summary>A TOML string.</summary>
    private static string Quote(string text) =>
        text.Any(char.IsControl) ? throw new ArgumentException("Not a path Codex can be given.", nameof(text)) : "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
