using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Limits;

/// <summary>
/// How SicTerm reads Antigravity's quota and context window without touching a credential or an agent file, as it does Claude
/// Code's (<see cref="ClaudeStatusLine"/>). agy runs a status line command with a JSON description of the session (agy 1.5.30,
/// December 13, 2026), and takes settings for one session alone with <c>--settings &lt;file&gt;</c>, which it never saves: SicTerm
/// starts agy with a file naming SicTermStatusLine.exe <c>--agent antigravity</c> as that command (<see cref="SettingsJson"/>).
/// The helper keeps the quota in the limits folder (<see cref="ReadingFile"/>) and the session's context window beside Claude
/// Code's, then runs the user's own agy status line, if any, with the same input. Of the JSON only the quota, the model, the
/// context window, the conversation's ID and its folder are read; its account's email is never read or kept.
/// </summary>
public static class AgyStatusLine
{
    /// <summary>What the helper is told on its command line to read agy's JSON.</summary>
    public const string AgentArgument = "antigravity";
    /// <summary>The kept quota reading, under the data folder's limits folder.</summary>
    public const string ReadingFile = "antigravity.json";

    /// <summary>The command agy runs, through cmd.exe /c: Claude Code's form (<see cref="ClaudeStatusLine.Command"/>), which cmd.exe takes too, and the agent named.</summary>
    public static string Command(string executable, string? dataDirectory, Func<string, string>? shortPath = null) =>
        ClaudeStatusLine.Command(executable, dataDirectory, shortPath) + " --agent " + AgentArgument;

    /// <summary>The settings SicTerm hands agy: the user's own status line kept field for field, with its command replaced by SicTerm's.</summary>
    public static string SettingsJson(string command, JsonObject? userStatusLine) => ClaudeStatusLine.SettingsJson(command, userStatusLine);

    /// <summary>Writes <see cref="SettingsJson"/> to the limits folder under a name taken from its content, as Claude Code's are. Returns its path.</summary>
    public static string WriteSettings(string dataDirectory, string json) => ClaudeStatusLine.WriteSettings(dataDirectory, json, SettingsPrefix);

    internal const string SettingsPrefix = "agy-settings-";

    /// <summary>
    /// The user's own agy status line: the <c>statusLine</c> of settings.json in agy's home, the one settings file agy 1.5.30
    /// reads it from. Null when it sets none, or when the one found is SicTerm's own.
    /// </summary>
    public static JsonObject? UserStatusLine(string agyHome)
    {
        try
        {
            var file = Path.Combine(agyHome, "settings.json");
            if (!File.Exists(file)) return null;
            var node = JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return node is JsonObject settings && settings["statusLine"] is JsonObject line && CommandOf(line) is { } command && !ClaudeStatusLine.IsSicsOwn(command) ? line : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>The kept quota reading in the data folder, its pools named by the kept groups (<see cref="AgyQuotaGroups"/>), or null.</summary>
    /// <summary>
    /// The kept Antigravity reading, its pools named by the groups kept with it, saying whether it could be read
    /// (<see cref="UsageLimits.TryReadKept"/>): a file of groups alone holds no reading.
    /// </summary>
    public static KeptRead TryRead(string dataDirectory, out LimitReading? reading)
    {
        reading = null;
        string text;
        try { text = File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), ReadingFile)); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return KeptRead.Missing; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return KeptRead.Unreadable; }
        var outcome = UsageLimits.Parsed(text, out reading);
        if (reading is not null) reading = AgyQuotaGroups.FromFile(text)?.Name(reading) ?? reading;
        return outcome;
    }

    public static LimitReading? Read(string dataDirectory)
    {
        var (reading, groups) = ReadFile(dataDirectory);
        return reading is null ? null : groups?.Name(reading) ?? reading;
    }

    /// <summary>The pools' names kept beside the reading, or null.</summary>
    public static AgyQuotaGroups? ReadGroups(string dataDirectory) => ReadFile(dataDirectory).Groups;

    /// <summary>
    /// The pools' names kept beside the reading: true with them, or with null when none are kept (no file, or one without groups);
    /// false when the file is there but could not be read, so a caller keeps the groups it knew rather than lose them.
    /// </summary>
    public static bool TryReadGroups(string dataDirectory, out AgyQuotaGroups? groups)
    {
        groups = null;
        string text;
        try { text = File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), ReadingFile)); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        groups = AgyQuotaGroups.FromFile(text);
        return true;
    }

    /// <summary>Keeps the pools' names beside the reading, which stays as it is.</summary>
    public static void WriteGroups(string dataDirectory, AgyQuotaGroups groups) => Write(dataDirectory, ReadFile(dataDirectory).Reading, groups);

    /// <summary>
    /// What <c>agy usage --json</c> printed, as kept groups (<see cref="AgyQuotaGroups.Parse"/>); only the groups' names, models
    /// and bucket keys are taken from it.
    /// </summary>
    public static AgyQuotaGroups? ParseUsage(string output, DateTimeOffset readAt) => AgyQuotaGroups.Parse(output, readAt);

    /// <summary>Whether agy should be asked for the pools' names: none kept, kept more than a day, or a pool the reading has that none names.</summary>
    public static bool GroupsWanted(AgyQuotaGroups? groups, LimitReading? reading, DateTimeOffset now) =>
        groups is null || groups.Stale(now) || !groups.Knows(reading);

    private static (LimitReading? Reading, AgyQuotaGroups? Groups) ReadFile(string dataDirectory)
    {
        string text;
        try { text = File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), ReadingFile)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return (null, null); }
        // A file of groups alone, kept before any reading, has no window.
        var reading = UsageLimits.Deserialize(text) is { } kept && (kept.Windows.Any() || kept.Pools is not null) ? kept : null;
        return (reading, AgyQuotaGroups.FromFile(text));
    }

    private static void Write(string dataDirectory, LimitReading? reading, AgyQuotaGroups? groups)
    {
        var root = reading is null ? new JsonObject() : JsonNode.Parse(UsageLimits.Serialize(reading)) as JsonObject ?? new JsonObject();
        if (groups is not null) root["groups"] = groups.ToNode();
        var folder = ClaudeStatusLine.LimitsFolder(dataDirectory);
        Directory.CreateDirectory(folder);
        ClaudeStatusLine.WriteAtomically(Path.Combine(folder, ReadingFile), root.ToJsonString());
    }

    /// <summary>agy's home, where its settings are: .gemini\antigravity-cli in the profile.</summary>
    public static string Home() => Agents.BuiltInAgents.AgyHome(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// What the helper does for agy: keeps the quota (<see cref="UsageLimits.FromAgyStatusLine"/>) and the session's context
    /// window (<see cref="ContextWindow.FromAgyStatusLine"/>, with <paramref name="origin"/>, the pane and the agy process it came
    /// from), then runs the user's own status line from <paramref name="agyHome"/>'s settings with the same input, in the folder
    /// agy was started in (<c>workspace.project_dir</c>), and returns what it prints, or "" when there is none.
    /// </summary>
    public static string Handle(string input, string dataDirectory, DateTimeOffset now, string agyHome, Func<string, string, string?, string?> runUserCommand,
        (string? Pane, int? AgentProcess) origin = default)
    {
        try
        {
            // The names kept beside the reading stay with it, and say which pool the session's model draws on.
            var groups = ReadGroups(dataDirectory);
            if (UsageLimits.FromAgyStatusLine(input, now, groups) is { } reading) Write(dataDirectory, reading, groups);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The next update writes it. */ }
        try
        {
            if (ContextWindow.FromAgyStatusLine(input, now) is { } context && ClaudeStatusLine.ContextFile(dataDirectory, context.SessionId) is { } file)
            {
                Directory.CreateDirectory(ClaudeStatusLine.ContextFolder(dataDirectory));
                ClaudeStatusLine.WriteAtomically(file, ContextWindow.Serialize(context with { Pane = origin.Pane, AgentProcess = origin.AgentProcess }));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The next update writes it. */ }
        var command = UserStatusLine(agyHome) is { } line ? CommandOf(line) : null;
        return string.IsNullOrWhiteSpace(command) ? "" : runUserCommand(command, input, ClaudeStatusLine.WorkingDirectory(input)) ?? "";
    }

    /// <summary>
    /// Runs the user's status line command as agy does, through cmd.exe /c, in <paramref name="folder"/> when it is one, and
    /// returns its standard output, or null when it could not run or did not finish within <see cref="ClaudeStatusLine.UserCommandTimeout"/>.
    /// </summary>
    public static string? RunUserCommand(string command, string input, string? folder)
    {
        // By its full path: a bare name is looked for in the current folder first, which here is the agent's.
        // /s: cmd.exe takes the quotes round the command away and runs what is inside as it stands, quotes and all.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /s /c \"" + command + "\"");
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.StandardInputEncoding = new UTF8Encoding(false);
        start.StandardOutputEncoding = Encoding.UTF8;
        if (folder is not null && Path.IsPathFullyQualified(folder) && Directory.Exists(folder)) start.WorkingDirectory = folder;
        return ClaudeStatusLine.RunUserCommand(start, input, ClaudeStatusLine.UserCommandTimeout);
    }

    private static string? CommandOf(JsonObject line) => line["command"] is JsonValue value && value.TryGetValue<string>(out var command) ? command : null;
}
