using System.Text;
using Sic.Core.Agents;
using Sic.Core.Shell;

namespace Sic.Core.Teams;

/// <summary>A task written for a sub-agent: the file, the nonce that names it, and the one line that points the agent at it.</summary>
public sealed record TaskFile(string Path, string Nonce, string Pointer);

/// <summary>
/// The first message of a sub-agent is a file, and the agent is started with one line pointing at it, never with the task on
/// its command line: the launch script is base64 in PowerShell's command line, so a long task would reach Windows' limit, and
/// npm's .cmd shims split on newlines and ampersands. The line carries the task's nonce in the file's name, so a conversation an agent names
/// itself (Codex, Antigravity) can be matched to the task that began it. The folder is one the agent can read: the data
/// folder's own <c>team-briefs</c>, except for an agent whose sandbox cannot read the data folder (Codex), whose briefs go under
/// %TEMP%, which Codex opens to its sandbox account itself (the December 15, 2026 probes). A brief is named for its role and
/// its ask, so the folder reads as a list of who was asked what; the nonce always ends the name.
/// </summary>
public static class TaskFiles
{
    /// <summary>The folder briefs are written to, in the data folder and under %TEMP%\SicTerm.</summary>
    public const string FolderName = "team-briefs";

    /// <summary>The folder briefs were written to before, still pruned (its <c>task-*.md</c> files) so older ones go.</summary>
    public const string LegacyFolderName = "tasks";

    /// <summary>How long a task file in the data folder is kept after it is written.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    /// <summary>How long a task file under %TEMP% is kept: a day, since Codex's sandbox account, and so any sandboxed command, reads it there.</summary>
    public static readonly TimeSpan TempKeep = TimeSpan.FromHours(24);

    /// <summary>The folder for a task <paramref name="adapter"/>'s agent will read.</summary>
    public static string Folder(AgentAdapter adapter, string dataDirectory, string tempDirectory) =>
        adapter.SandboxReadsDataFolder ? System.IO.Path.Combine(dataDirectory, FolderName) : System.IO.Path.Combine(tempDirectory, "SicTerm", FolderName);

    private const string ChildPrefix = "agent-";
    internal const string Marker = ".sicterm-briefs";

    /// <summary>One random folder per child, reused for its follow-ups. Its name is independent of the pane token.</summary>
    public static string NewChildFolder(AgentAdapter adapter, string dataDirectory, string tempDirectory) =>
        Path.Combine(Folder(adapter, dataDirectory, tempDirectory), ChildPrefix + TeamIds.NewToken());

    /// <summary>The folder <see cref="NewChildFolder"/> made, from the name of it that was saved.</summary>
    /// <exception cref="ArgumentException">It is no name of such a folder.</exception>
    public static string ChildFolder(AgentAdapter adapter, string dataDirectory, string tempDirectory, string name) => IsChildFolderName(name)
        ? Path.Combine(Folder(adapter, dataDirectory, tempDirectory), name) : throw new ArgumentException("Not a sub-agent's folder of briefs.", nameof(name));

    private static bool IsChildFolder(string folder) => IsChildFolderName(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));

    internal static bool IsChildFolderName(string name) => name.StartsWith(ChildPrefix, StringComparison.Ordinal) && name.Length == ChildPrefix.Length + 32
        && name[ChildPrefix.Length..].All(char.IsAsciiHexDigit);

    public static string ClaudeReadRule(string childFolder) =>
        "Read(" + Path.GetFullPath(childFolder).Replace('\\', '/').TrimEnd('/') + "/**)";

    /// <summary>The same for a folder on a Linux host. Claude Code takes a path that begins with one slash as below its settings, and with two as a full one.</summary>
    public static string ClaudeReadRuleAt(string folder) => "Read(/" + folder.TrimEnd('/') + "/**)";

    /// <summary>
    /// The options that let Claude Code on a Linux host read the briefs in <paramref name="folder"/> (<see cref="Bridges.LinuxTaskFiles.FolderOf"/>)
    /// without asking, and change nothing among any pane's. A deny goes before every allow, so no sibling's can be denied the reading: the working folder is kept from holding them
    /// instead (<see cref="Bridges.HostSandbox"/>). <c>Edit</c> stands for every tool that writes files. Each option takes every word up to the next one, so another has to follow.
    /// </summary>
    /// <exception cref="ArgumentException">It is not a folder of a pane's briefs, so what to deny is not known.</exception>
    public static string[] ClaudeBriefOptionsAt(string folder) =>
        ["--allowedTools", ClaudeReadRuleAt(folder), "--disallowedTools", "Edit(/" + (Bridges.LinuxTaskFiles.RootOf(folder) ?? throw new ArgumentException("Not a folder of briefs.", nameof(folder))) + "/**)"];

    /// <summary>
    /// Writes the task and returns it with the line that points at it. The nonce names the file, so it is in the pointer, where
    /// transcripts are matched by it, and is kept out of the text, so a sub-agent has no reason to repeat it.
    /// </summary>
    /// <param name="from">Who sends it, as the sub-agent should read it ("Claude Code (lead)").</param>
    /// <param name="role">The role the sub-agent is given.</param>
    /// <param name="voice">Settings → SicTeams' voice: a first brief opens with the teammate guidelines it gives (<see cref="Guidelines"/>); none without it.</param>
    /// <param name="followUp">A follow-up too long to type: headed as a message, with no guidelines.</param>
    /// <param name="summary">The lead's short summary of the ask; taken from the text's first line when left out (<see cref="SummaryOf"/>).</param>
    /// <param name="rules">The user's instructions that go after a follow-up (<see cref="RulesDelivery.AfterMessage"/>), whole however long the text is.</param>
    public static TaskFile Write(string folder, string from, string role, string text, string? nonce = null, TeamVoice? voice = null, bool followUp = false, string? summary = null, string? rules = null)
    {
        var (name, body, ask) = Compose(from, role, text, nonce ??= TeamIds.NewNonce(), voice, followUp, summary, rules);
        var path = WriteBody(folder, name, body);
        return new TaskFile(path, nonce, Pointer(path, from, role, ask, followUp));
    }

    /// <summary>Writes a file an agent is pointed at, as it is to stand, in a folder <see cref="NewChildFolder"/> named; its path.</summary>
    /// <exception cref="IOException">The folder is behind a link, or something has the file's name already: nothing is written over or through it.</exception>
    internal static string WriteBody(string folder, string name, string body)
    {
        // Looked for before the folders are made, so none is made through a link, and again once they are there.
        var full = Path.GetFullPath(folder);
        void Unlinked() { if (FolderLinks.Below(BaseOf(full), full)) throw new IOException("The brief folder is a link."); }
        Unlinked();
        Directory.CreateDirectory(full);
        Unlinked();
        var path = System.IO.Path.Combine(folder, name);
        // A new file is made through a link that leads nowhere yet, so one is looked for by itself.
        if (IsLink(path)) throw new IOException("The brief is a link.");
        using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))) writer.Write(body);
        // Mark after writing so a concurrent prune cannot mistake a new folder for an empty one.
        if (IsChildFolder(folder) && !File.Exists(Path.Combine(folder, Marker)))
            File.Open(Path.Combine(folder, Marker), FileMode.CreateNew, FileAccess.Write).Dispose();
        return path;
    }

    private static bool IsLink(string file) => new FileInfo(file).LinkTarget is not null;

    /// <summary>
    /// Removes <paramref name="file"/> and its <paramref name="beside"/> from a folder <see cref="NewChildFolder"/> named, and then the folder, once nobody needs them.
    /// It is looked at first: one that a link leads to, that has no mark of SicTerm's, that does not hold that very file, or that holds a link or anything else at all is left
    /// whole. What is in use goes by its age (<see cref="PruneAll"/>).
    /// </summary>
    /// <returns>Whether the folder is gone.</returns>
    internal static bool Drop(string folder, string file, params string[] beside)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            var marker = Path.Combine(full, Marker);
            if (!IsChildFolder(full) || FolderLinks.Below(BaseOf(full), full) || !File.Exists(marker) || !File.Exists(Path.Combine(full, file))) return false;
            string[] known = [Marker, file, .. beside];
            if (Directory.EnumerateFileSystemEntries(full).Any(path => !known.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) || Directory.Exists(path) || IsLink(path))) return false;
            // By name alone, the mark last: what comes meanwhile stays, with a folder that is still known for SicTerm's.
            foreach (var name in known.Skip(1)) File.Delete(Path.Combine(full, name));
            if (Directory.EnumerateFileSystemEntries(full).Any(path => path != marker)) return false;
            File.Delete(marker);
            Directory.Delete(full);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The folder SicTerm's folders of briefs are made in, which <paramref name="folder"/> is in: the data folder, or %TEMP% above its SicTerm
    /// folder. No folder below it, on the way to the briefs, may be a link. For a folder that is in no <see cref="FolderName"/>, the one it is in.
    /// </summary>
    private static string BaseOf(string folder)
    {
        for (var at = new DirectoryInfo(folder); at.Parent is { } parent; at = parent)
        {
            if (!at.Name.Equals(FolderName, StringComparison.OrdinalIgnoreCase)) continue;
            return parent.Name.Equals("SicTerm", StringComparison.OrdinalIgnoreCase) && parent.Parent is { } temp ? temp.FullName : parent.FullName;
        }
        return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) ?? folder;
    }

    /// <summary>A task's file as it is to be written, on whichever host: its name, what it holds, and the ask its pointer names.</summary>
    public static (string Name, string Body, string Ask) Compose(string from, string role, string text, string nonce, TeamVoice? voice = null, bool followUp = false, string? summary = null, string? rules = null)
    {
        var ask = SummaryOf(summary, text);
        var named = TeamText.OneLine(role, 200);
        var body = new StringBuilder()
            .Append(followUp ? "# Message for " : "# Brief for ").Append(named.Length > 0 ? named : "a teammate").Append('\n').Append('\n')
            .Append("From: ").Append(TeamText.OneLine(from, 200)).Append('\n')
            .Append("Your role: ").Append(named).Append('\n').Append('\n');
        if (voice is not null && !followUp) body.Append(Guidelines(voice, from)).Append("## Task\n\n");
        body.Append(TeamText.Clean(text)).Append('\n');
        // Beside the text's own limit: a text of full length takes nothing from them.
        if (rules is not null) body.Append('\n').Append(rules).Append('\n');
        return (FileName(role, ask, nonce, followUp), body.ToString(), ask);
    }

    /// <summary>
    /// A brief's file name: <c>&lt;role&gt;-&lt;topic&gt;-&lt;nonce&gt;.md</c>, or <c>&lt;role&gt;-followup-&lt;topic&gt;-&lt;nonce&gt;.md</c> for a
    /// follow-up, in lowercase ASCII (<see cref="TeamWorktrees.Slug"/>), the topic cut at a word. The nonce is kept as it is and
    /// last, where transcripts are matched by it (<see cref="TranscriptTail"/>).
    /// </summary>
    public static string FileName(string? role, string? summary, string nonce, bool followUp = false)
    {
        var name = new StringBuilder(TeamWorktrees.Slug(role, "teammate", 24));
        if (followUp) name.Append("-followup");
        if (TeamWorktrees.TopicSlug(summary, 40) is { Length: > 0 } topic) name.Append('-').Append(topic);
        return name.Append('-').Append(nonce).Append(".md").ToString();
    }

    /// <summary>The words that head a task but say nothing of it, passed over when its summary is taken from its text.</summary>
    private static readonly HashSet<string> Boilerplate = new(StringComparer.OrdinalIgnoreCase)
    {
        "task", "the task", "your task", "brief", "context", "background", "instructions", "overview", "summary", "goal", "goals",
        "objective", "details", "notes", "request", "ask", "hi", "hello", "hey"
    };

    /// <summary>Whether <paramref name="line"/> only heads what follows it ("Task", "Summary").</summary>
    internal static bool IsBoilerplate(string line) => Boilerplate.Contains(line);

    /// <summary>
    /// The ask in a few words: <paramref name="summary"/> on one line when given, else the first meaningful line of
    /// <paramref name="text"/> (markdown heading marks, bullets, quotes, emphasis and code fences dropped; blank lines, rules and
    /// boilerplate headings such as "Task" or "Context" passed over). Cut at a word within <paramref name="maxChars"/>; empty when
    /// there is nothing to take. It names files, a folder and a branch, and is kept with Team Comms, so a key, token or password is taken
    /// out first, of the whole line: what a cut leaves of one is none any more to whoever looks for it.
    /// </summary>
    public static string SummaryOf(string? summary, string? text, int maxChars = 80)
    {
        if (TeamText.OneLine(summary, TeamText.MaxLength) is { Length: > 0 } given) return TeamText.Shorten(Hidden(given), maxChars).TrimEnd('.', ' ');
        foreach (var raw in TeamText.Clean(text).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.Trim('-', '=', '*', '_', ' ').Length == 0) continue;
            line = Hidden(line).TrimStart('#', '>', ' ', '\t');
            if (line.Length > 1 && line[0] is '-' or '*' or '+' && line[1] == ' ') line = line[2..];
            line = line.Replace("**", "", StringComparison.Ordinal).Replace("__", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal);
            line = TeamText.OneLine(line).TrimEnd(':', ' ');
            if (line.Length == 0 || Boilerplate.Contains(line)) continue;
            // A long first line gives its first sentence, when that is a sentence and not a word or two.
            if (line.Length > maxChars && line.IndexOf(". ", StringComparison.Ordinal) is var stop and >= 12 && stop < maxChars) line = line[..stop];
            return TeamText.Shorten(line, maxChars).TrimEnd('.', ' ');
        }
        return "";
    }

    /// <summary>A sub-agent's role as it is named everywhere, on one line and without a key, token or password, which is looked for before the cut (<see cref="SummaryOf"/>).</summary>
    public static string RoleOf(string? role) => TeamText.OneLine(Hidden(TeamText.OneLine(role)), 60);

    /// <summary>A line without what <see cref="SecretScanner"/> finds in it. Of a very long one its start alone, far more than any cut of it keeps: the window's thread waits for this.</summary>
    private static string Hidden(string line) => RedactedCopy.LookAtMarkdown(line.Length > MostLooked ? line[..MostLooked] : line).Clean.Text;

    private const int MostLooked = 8 * 1024;

    /// <summary>
    /// The teammate guidelines at the head of a sub-agent's first brief: who leads, the user's name, an opening line when Settings →
    /// SicTeams asks for one, how to speak and when to ask the user, a verdict-first hand-back, the task's scope, and the user's own
    /// instructions for teammates. Ends with a blank line.
    /// </summary>
    public static string Guidelines(TeamVoice voice, string from)
    {
        var lead = TeamText.OneLine(from, 200);
        var name = voice.Name;
        var who = name ?? "the user";
        var text = new StringBuilder("## Teammate guidelines\n");
        void Line(string line) => text.Append("- ").Append(line).Append('\n');
        Line("You are a teammate of " + (lead.Length > 0 ? lead : "the lead") + ", who leads this work in SicTerm" + (name is null ? "." : "; the user is " + name + "."));
        if (voice.SubAgentGreeting)
            Line("Start by confirming receipt from " + (lead.Length > 0 ? lead : "the lead") + " and briefly summarizing the ask in 1–2 sentences (what you are doing and which files or folders you are working in) so "
                + who + " watching this pane sees the handoff clearly and can find this session later, then get to work.");
        Line(voice.Style switch
        {
            TeamStyle.Concise => "Keep progress notes brief. When you need input from " + who + ", ask in one plain line in this pane, where " + who + " answers.",
            TeamStyle.Minimal => "When you need input from " + who + ", ask in this pane.",
            _ => "Speak plainly, as a teammate would. When you need input from " + who + ", ask " + (name ?? "them") + " directly in this pane, where " + who + " answers."
        });
        Line("Your reply at the end of each turn goes to the lead as it is: verdict first, then the evidence (files, lines, commands run), then anything left open.");
        Line("Stay within this task. Never run another coding agent's command (Antigravity, Claude Code, Codex, Grok, OpenCode) in a shell.");
        if (TeamSkill.Custom(voice.CustomTeammateInstructions) is { } custom) text.Append('\n').Append(TeamSkill.TeammateHeading).Append('\n').Append(custom).Append('\n');
        return text.Append('\n').ToString();
    }

    /// <summary>
    /// The line that starts a sub-agent on a brief, or points it at a follow-up too long to type: who sent it to whom, the ask in a
    /// few words and the file, on one line ("[From Codex (lead) -> Reviewer] Audit the leader screens - full brief at C:\…\x.md; read
    /// it and follow its instructions."). The sender, role and summary keep only characters that pass a launch script and an npm
    /// .cmd shim unchanged (<see cref="TeamText.PointerSafe"/>), and the line's own marks are plain ASCII ("->", " - "), which no
    /// code page on the way changes; with no summary the line reads "Full brief at …".
    /// </summary>
    public static string Pointer(string path, string? from = null, string? role = null, string? summary = null, bool followUp = false)
    {
        // Brackets left without a partner by the cut are dropped: the line's own bracket must balance.
        var sender = TeamText.Balanced(TeamText.PointerSafe(from, 200));
        var named = TeamText.Balanced(TeamText.PointerSafe(role, 60));
        var ask = TeamText.PointerSafe(summary, 120);
        var head = "[From " + (sender.Length > 0 ? sender : "the lead") + " -> " + (named.Length > 0 ? named : "teammate") + "] ";
        var at = " at " + TeamText.OneLine(path, 1024) + "; read it and follow its instructions.";
        if (followUp) return head + "Follow-up" + (ask.Length > 0 ? ": " + ask : "") + " - full message" + at;
        return head + (ask.Length > 0 ? ask + " - full brief" : "Full brief") + at;
    }

    /// <summary>Deletes briefs older than <paramref name="keep"/> (<see cref="Keep"/> by default); returns how many went. A file in use is left for next time.</summary>
    /// <param name="pattern">The files to look at: every brief (<c>*.md</c>) in <see cref="FolderName"/>, <c>task-*.md</c> in the legacy folder.</param>
    public static int Prune(string folder, DateTimeOffset now, TimeSpan? keep = null, string pattern = "*.md") =>
        Prune(BaseOf(Path.GetFullPath(folder)), Path.GetFullPath(folder), now, keep ?? Keep, pattern);

    /// <summary>The same, of a folder below <paramref name="root"/>: with a link anywhere on the way from there, what is in it is not SicTerm's to delete.</summary>
    private static int Prune(string root, string folder, DateTimeOffset now, TimeSpan keep, string pattern = "*.md")
    {
        if (FolderLinks.Below(root, folder) || !Directory.Exists(folder)) return 0;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(folder, pattern))
        {
            try
            {
                if (now - File.GetLastWriteTimeUtc(file) < keep) continue;
                File.Delete(file);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    // Retain the old flat layout's expiry. Descend just one level, only into marked folders, and never delete recursively.
    private static int PruneBriefs(string root, string briefs, DateTimeOffset now, TimeSpan keep)
    {
        var removed = Prune(root, briefs, now, keep);
        if (FolderLinks.Below(root, briefs) || !Directory.Exists(briefs)) return removed;
        foreach (var folder in Directory.EnumerateDirectories(briefs, ChildPrefix + "*"))
        {
            try
            {
                var marker = Path.Combine(folder, Marker);
                if (!IsChildFolder(folder) || FolderLinks.Below(root, folder) || !File.Exists(marker)) continue;
                removed += Prune(root, folder, now, keep);
                if (Directory.EnumerateFileSystemEntries(folder).Any(path => path != marker) || FolderLinks.Below(root, folder)) continue;
                File.Delete(marker);
                Directory.Delete(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>
    /// Prunes both folders briefs are written to: the data folder's (<see cref="Keep"/>) and the one under %TEMP% (<see cref="TempKeep"/>),
    /// and the legacy <c>tasks</c> folder beside each, so briefs written before the rename go too. Nothing is deleted in one that a link below
    /// the data folder or %TEMP% leads to.
    /// </summary>
    public static int PruneAll(string dataDirectory, string tempDirectory, DateTimeOffset now)
    {
        var (data, temp) = (Path.GetFullPath(dataDirectory), Path.GetFullPath(tempDirectory));
        var inTemp = Path.Combine(temp, "SicTerm");
        return PruneBriefs(data, Path.Combine(data, FolderName), now, Keep) + PruneBriefs(temp, Path.Combine(inTemp, FolderName), now, TempKeep)
            + Prune(data, Path.Combine(data, LegacyFolderName), now, Keep, "task-*.md") + Prune(temp, Path.Combine(inTemp, LegacyFolderName), now, TempKeep, "task-*.md");
    }
}

/// <summary>
/// Text an agent gives SicTerm to put before another agent. Control characters go (an escape could end a bracketed paste and
/// type keys, a carriage return could press Enter on a prompt), apart from newlines and tabs; length is bounded.
/// </summary>
public static class TeamText
{
    /// <summary>The longest task or message SicTerm passes on, in characters.</summary>
    public const int MaxLength = 64 * 1024;

    /// <summary>The text with every control character but newline and tab removed, newlines made \n, cut at <paramref name="max"/>.</summary>
    public static string Clean(string? text, int max = MaxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var builder = new StringBuilder(Math.Min(normalized.Length, max));
        foreach (var c in normalized)
        {
            if (builder.Length >= max) break;
            if (c is '\n' or '\t' || !(char.IsControl(c) || c is (char)0x2028 or (char)0x2029)) builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>The text on one line: <see cref="Clean"/>, with newlines and tabs as spaces, runs of spaces as one, trimmed.</summary>
    public static string OneLine(string? text, int max = MaxLength)
    {
        var clean = Clean(text, max).Replace('\n', ' ').Replace('\t', ' ');
        while (clean.Contains("  ", StringComparison.Ordinal)) clean = clean.Replace("  ", " ", StringComparison.Ordinal);
        return clean.Trim();
    }

    /// <summary>
    /// <paramref name="text"/> with every square bracket that has no partner dropped, so a name cut short ("QA [phase") never
    /// leaves the sender's bracket of a line open (<see cref="TranscriptTail.Requests"/> finds its end where brackets balance).
    /// </summary>
    public static string Balanced(string text)
    {
        if (text.IndexOfAny(['[', ']']) < 0) return text;
        var keep = new bool[text.Length];
        var open = new Stack<int>();
        for (var index = 0; index < text.Length; index++)
        {
            keep[index] = text[index] is not ('[' or ']');
            if (text[index] == '[') open.Push(index);
            else if (text[index] == ']' && open.Count > 0) { keep[open.Pop()] = true; keep[index] = true; }
        }
        var builder = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
            if (keep[index]) builder.Append(text[index]);
        return OneLine(builder.ToString());
    }

    /// <summary>
    /// A follow-up as the sub-agent sees it typed into its prompt: one line, marked with who sent it. A message longer than
    /// <paramref name="inline"/> characters, or of more than one line, goes into a task file instead, and this line points at it.
    /// </summary>
    public static bool FitsInline(string message, int inline = 600) => message.Length <= inline && !message.Contains('\n');

    /// <summary>
    /// <paramref name="text"/> on one line with only the characters a launch line passes unchanged: ASCII letters and digits, spaces and
    /// <c>. , : ; ' ( ) [ ] - / + # ? _ @ =</c>. Quotes, %, &amp;, |, &lt;, &gt;, ^, !, backslashes, backticks, $ and the like become
    /// spaces, since an npm .cmd shim runs the line through cmd.exe. Cut at a word within <paramref name="max"/>.
    /// </summary>
    public static string PointerSafe(string? text, int max)
    {
        var line = OneLine(text, Math.Max(max * 4, 256));
        var builder = new StringBuilder(line.Length);
        foreach (var c in line)
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or ',' or ':' or ';' or '\'' or '(' or ')' or '[' or ']' or '-' or '/' or '+' or '#' or '?' or '_' or '@' or '=' ? c : ' ');
        return Shorten(OneLine(builder.ToString()), max);
    }

    /// <summary>One line of text cut to <paramref name="max"/> characters at the last word break that keeps at least half, trailing punctuation trimmed.</summary>
    public static string Shorten(string text, int max)
    {
        if (text.Length <= max) return text.TrimEnd(',', ';', ':', ' ', '-');
        var cut = text.LastIndexOf(' ', max);
        var kept = cut >= max / 2 ? text[..cut] : text[..max];
        return kept.TrimEnd(',', ';', ':', ' ', '-', '(', '[');
    }

    /// <summary>
    /// The line typed into a sub-agent for a follow-up: who it is from, then the message. With <paramref name="marker"/> (a nonce
    /// new for this message, <see cref="TeamIds.NewNonce"/>), the sender's bracket ends with it ("[From Codex (lead) #k3m9ab] …"),
    /// so the sub-agent's transcript shows which request is this message's (<see cref="TranscriptTail.MarkedReply"/>) while the
    /// sub-agent reads a short reference beside its sender.
    /// </summary>
    public static string FollowUp(string from, string message, string? marker = null) =>
        "[From " + Balanced(OneLine(from, 200)) + (marker is { Length: > 0 } ? " #" + OneLine(marker, 32) : "") + "] " + OneLine(message);
}
