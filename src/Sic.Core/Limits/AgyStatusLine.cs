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
    public static string WriteSettings(string dataDirectory, string json) => ClaudeStatusLine.WriteSettings(dataDirectory, json, "agy-settings-");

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

    /// <summary>The kept quota reading in the data folder, or null.</summary>
    public static LimitReading? Read(string dataDirectory)
    {
        try { return UsageLimits.Deserialize(File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), ReadingFile))); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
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
            if (UsageLimits.FromAgyStatusLine(input, now) is { } reading) ClaudeStatusLine.WriteReading(dataDirectory, ReadingFile, reading);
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
