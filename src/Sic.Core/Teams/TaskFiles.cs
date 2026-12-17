using System.Text;
using Sic.Core.Agents;

namespace Sic.Core.Teams;

/// <summary>A task written for a sub-agent: the file, the nonce that names it, and the one line that points the agent at it.</summary>
public sealed record TaskFile(string Path, string Nonce, string Pointer);

/// <summary>
/// The first message of a sub-agent is a file, and the agent is started with one line pointing at it, never with the task on
/// its command line: the launch script is base64 in PowerShell's command line, so a long task would reach Windows' limit, and
/// npm's .cmd shims split on newlines and ampersands. The line carries the task's nonce, so a conversation an agent names
/// itself (Codex, Antigravity) can be matched to the task that began it. The folder is one the agent can read: the data
/// folder's own <c>tasks</c>, except for an agent whose sandbox cannot read the data folder (Codex), whose tasks go under
/// %TEMP%, which Codex opens to its sandbox account itself (the December 15, 2026 probes).
/// </summary>
public static class TaskFiles
{
    /// <summary>How long a task file in the data folder is kept after it is written.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    /// <summary>How long a task file under %TEMP% is kept: a day, since Codex's sandbox account, and so any sandboxed command, reads it there.</summary>
    public static readonly TimeSpan TempKeep = TimeSpan.FromHours(24);

    /// <summary>The folder for a task <paramref name="adapter"/>'s agent will read.</summary>
    public static string Folder(AgentAdapter adapter, string dataDirectory, string tempDirectory) =>
        adapter.SandboxReadsDataFolder ? System.IO.Path.Combine(dataDirectory, "tasks") : System.IO.Path.Combine(tempDirectory, "SicTerm", "tasks");

    /// <summary>
    /// Writes the task and returns it with the line that points at it. The nonce names the file and ends the pointer, where
    /// transcripts are matched by it, and is kept out of the text, so a sub-agent has no reason to repeat it.
    /// </summary>
    /// <param name="from">Who sends it, as the sub-agent should read it ("Claude Code (lead)").</param>
    /// <param name="role">The role the sub-agent is given.</param>
    /// <param name="voice">Settings → SicTeams' voice: a first brief opens with the teammate guidelines it gives (<see cref="Guidelines"/>); none without it.</param>
    /// <param name="followUp">A follow-up too long to type: headed as a message, with no guidelines.</param>
    public static TaskFile Write(string folder, string from, string role, string text, string? nonce = null, TeamVoice? voice = null, bool followUp = false)
    {
        nonce ??= TeamIds.NewNonce();
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, "task-" + nonce + ".md");
        var named = TeamText.OneLine(role, 200);
        var body = new StringBuilder()
            .Append(followUp ? "# Message for " : "# Brief for ").Append(named.Length > 0 ? named : "a teammate").Append('\n').Append('\n')
            .Append("From: ").Append(TeamText.OneLine(from, 200)).Append('\n')
            .Append("Your role: ").Append(named).Append('\n').Append('\n');
        if (voice is not null && !followUp) body.Append(Guidelines(voice, from)).Append("## Task\n\n");
        body.Append(TeamText.Clean(text)).Append('\n');
        File.WriteAllText(path, body.ToString(), new UTF8Encoding(false));
        return new TaskFile(path, nonce, Pointer(path, nonce));
    }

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
        if (voice.SubAgentGreeting) Line("Open with a one-line acknowledgment of the task, then get to work.");
        Line(voice.Style switch
        {
            TeamStyle.Concise => "Keep progress notes brief. When you need input from " + who + ", ask in one plain line in this pane, where " + who + " answers.",
            TeamStyle.Minimal => "When you need input from " + who + ", ask in this pane.",
            _ => "Speak plainly, as a teammate would. When you need input from " + who + ", ask " + (name ?? "them") + " directly in this pane, where " + who + " answers."
        });
        Line("Your reply at the end of each turn goes to the lead as it is: verdict first, then the evidence (files, lines, commands run), then anything left open.");
        Line("Stay within this task. Never run another coding agent's command (Claude Code, Codex, Antigravity, OpenCode, Hermes) in a shell.");
        if (TeamSkill.Custom(voice.CustomTeammateInstructions) is { } custom) text.Append("\nFrom the user, in Settings → SicTeams:\n").Append(custom).Append('\n');
        return text.Append('\n').ToString();
    }

    /// <summary>The line that starts a sub-agent on a task file.</summary>
    public static string Pointer(string path, string nonce) =>
        "Read the task file " + TeamText.OneLine(path, 1024) + " and do what it says. Task " + nonce + ".";

    /// <summary>Deletes task files older than <paramref name="keep"/> (<see cref="Keep"/> by default); returns how many went. A file in use is left for next time.</summary>
    public static int Prune(string folder, DateTimeOffset now, TimeSpan? keep = null)
    {
        if (!Directory.Exists(folder)) return 0;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "task-*.md"))
        {
            try
            {
                if (now - File.GetLastWriteTimeUtc(file) < (keep ?? Keep)) continue;
                File.Delete(file);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>Prunes both folders tasks are written to: the data folder's (<see cref="Keep"/>) and the one under %TEMP% (<see cref="TempKeep"/>).</summary>
    public static int PruneAll(string dataDirectory, string tempDirectory, DateTimeOffset now) =>
        Prune(System.IO.Path.Combine(dataDirectory, "tasks"), now, Keep) + Prune(System.IO.Path.Combine(tempDirectory, "SicTerm", "tasks"), now, TempKeep);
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
    /// A follow-up as the sub-agent sees it typed into its prompt: one line, marked with who sent it. A message longer than
    /// <paramref name="inline"/> characters, or of more than one line, goes into a task file instead, and this line points at it.
    /// </summary>
    public static bool FitsInline(string message, int inline = 600) => message.Length <= inline && !message.Contains('\n');

    /// <summary>The line typed into a sub-agent for a follow-up: who it is from, then the message.</summary>
    public static string FollowUp(string from, string message) => "[From " + OneLine(from, 200) + "] " + OneLine(message);
}
