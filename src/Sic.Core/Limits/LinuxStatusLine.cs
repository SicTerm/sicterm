using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Sic.Core.Agents;
using Sic.Core.Bridges;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Limits;

/// <summary>
/// <c>sic statusline</c>: the status line command SicTerm gives Claude Code and Antigravity on a Linux host, in place of
/// <c>SicTermStatusLine.exe</c> (<see cref="ClaudeStatusLine"/>, <see cref="AgyStatusLine"/>). It takes the readings out of the agent's JSON
/// here, tells SicTerm those alone over the bridge, and runs the user's own status line here with the same input, printing what it prints. A
/// bridge that is not there, or is slow, costs the user's line nothing.
/// </summary>
public static class LinuxStatusLine
{
    public const string Command = "statusline";
    /// <summary>How long SicTerm may take to be told.</summary>
    internal static readonly TimeSpan PublishLimit = TimeSpan.FromSeconds(2);
    /// <summary>The most an agent's JSON may be.</summary>
    private const int MostInput = 4 * 1024 * 1024;

    public static async Task<int> RunAsync(string[] arguments, Stream input, Stream output)
    {
        if (!OperatingSystem.IsLinux())
        {
            await Console.Error.WriteLineAsync("sic: statusline is for the agents SicTerm starts on a Linux host.").ConfigureAwait(false);
            return 2;
        }
        try
        {
            var tool = Array.IndexOf(arguments, "--agent") is var at and >= 0 && at + 1 < arguments.Length && arguments[at + 1] == AgyStatusLine.AgentArgument ? "agy" : "claude";
            var bytes = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (await input.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var read)
            {
                if (bytes.Length + read > MostInput) return 0;
                bytes.Write(buffer, 0, read);
            }
            var pane = Environment.GetEnvironmentVariable(PaneOrigin.PaneVariable);
            var printed = await HandleAsync(new UTF8Encoding(false).GetString(bytes.ToArray()), tool, PaneId(pane), DateTimeOffset.UtcNow,
                tool == "agy" ? AgyStatusLine.Home() : ClaudeStatusLine.Home(), PublishAsync, RunUserCommand).ConfigureAwait(false);
            if (printed.Length > 0) { await output.WriteAsync(new UTF8Encoding(false).GetBytes(printed)).ConfigureAwait(false); await output.FlushAsync().ConfigureAwait(false); }
        }
        // Nothing here may fail the agent's interface; the next update tries again.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return 0;
    }

    /// <summary>Tells SicTerm the readings while the user's own line runs, and returns what that prints.</summary>
    /// <param name="pane">The pane's id, from its variable; null outside one.</param>
    /// <param name="home">The agent's home, whose settings have the user's own status line.</param>
    /// <param name="publish">Tells SicTerm; whatever becomes of it is no matter here.</param>
    /// <param name="runUserCommand">Runs the user's command with the input, in a folder when one is given.</param>
    internal static async Task<string> HandleAsync(string input, string tool, string? pane, DateTimeOffset now, string home, Func<StatusLineReport, CancellationToken, Task> publish, Func<string, string, string?, string?> runUserCommand)
    {
        var told = Report(input, tool, pane, now) is { } report ? TellAsync(report) : Task.CompletedTask;
        var line = tool == "agy" ? AgyStatusLine.UserStatusLine(home) : ClaudeStatusLine.UserStatusLine(home, ClaudeStatusLine.WorkingDirectory(input));
        var command = line is null ? null : ClaudeStatusLine.CommandOf(line);
        var printed = string.IsNullOrWhiteSpace(command) ? "" : runUserCommand(command, input, tool == "agy" ? ClaudeStatusLine.WorkingDirectory(input) : null) ?? "";
        await told.ConfigureAwait(false);
        return printed;

        async Task TellAsync(StatusLineReport said)
        {
            // Not on the thread the user's line is about to be run from.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            using var limit = new CancellationTokenSource(PublishLimit);
            try { await publish(said, limit.Token).WaitAsync(PublishLimit).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or TimeoutException or InvalidOperationException or ArgumentException) { }
        }
    }

    /// <summary>What there is to tell of <paramref name="input"/>; null outside a pane, and without a reading in it.</summary>
    internal static StatusLineReport? Report(string input, string tool, string? pane, DateTimeOffset now)
    {
        if (pane is null) return null;
        var limits = tool == "agy" ? UsageLimits.FromAgyStatusLine(input, now) : UsageLimits.FromClaudeStatusLine(input, now);
        var context = tool == "agy" ? ContextWindow.FromAgyStatusLine(input, now) : ContextWindow.FromClaudeStatusLine(input, now);
        // Told without a number beside it too: a session has none before its first reply, and one begun with /clear is another from the start.
        var session = tool == "claude" ? SessionOf(input) : null;
        return limits is null && context is null && session is null ? null
            : new(tool, pane, now, limits is null ? null : UsageLimits.Serialize(limits), context is null ? null : ContextWindow.Serialize(context), session);
    }

    /// <summary>The session Claude Code's JSON names; null when it names none.</summary>
    private static string? SessionOf(string input)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("session_id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is { } session && AgentLaunchBuilder.IsExactSessionId("claude", session) ? session : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The pane's own id, from a name that may have its host before it.</summary>
    internal static string? PaneId(string? pane) => pane?[(pane.LastIndexOf(':') + 1)..] is { } id && PaneOrigin.IsPaneId(id) ? id : null;

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "sh", "bash", "dash", "zsh", "fish", "ksh", "env" };

    /// <summary>The processes above <paramref name="process"/>, the nearest first, and the nearest that is no shell: for the bridge, of the one that connected to it.</summary>
    internal static (IReadOnlyList<int> Ancestors, int? Agent) Ancestors(int process, Func<int, (int Parent, string? Name)?> processOf)
    {
        var above = new List<int>();
        int? agent = null;
        for (var at = processOf(process)?.Parent ?? 0; at > 1 && above.Count < 32 && !above.Contains(at) && processOf(at) is { } entry; at = entry.Parent)
        {
            above.Add(at);
            if (agent is null && entry.Name is { } name && !Shells.Contains(name)) agent = at;
        }
        return (above, agent);
    }

    [SupportedOSPlatform("linux")]
    internal static (int Parent, string? Name)? ProcessOf(int process) => LinuxNative.ProcessOf(process) is { } found ? (found.Parent, NameOf(process)) : null;

    [SupportedOSPlatform("linux")]
    private static string? NameOf(int process)
    {
        try { return File.ReadAllText("/proc/" + process + "/comm").Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    [SupportedOSPlatform("linux")]
    private static async Task PublishAsync(StatusLineReport report, CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable(LaunchVariables.Bridge) is not { Length: > 0 } socket) return;
        await using var stream = await LinuxNative.ConnectAsync(socket, cancellationToken).ConfigureAwait(false);
        await SendAsync(stream, report, cancellationToken).ConfigureAwait(false);
        stream.Socket.Shutdown(SocketShutdown.Send);
        // The end from the other side: it has been read.
        await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What goes over the bridge's socket: the kind, and the one line.</summary>
    internal static async Task SendAsync(Stream stream, StatusLineReport report, CancellationToken cancellationToken)
    {
        await BridgeRelay.WriteKindAsync(stream, BridgeKind.StatusLine, cancellationToken).ConfigureAwait(false);
        await BridgeLines.WriteAsync(stream, report, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the user's status line here, through sh as the agents do; null when it could not run or did not finish in time.</summary>
    private static string? RunUserCommand(string command, string input, string? folder) => ClaudeStatusLine.RunUserCommand(UserCommand(command, folder), input, ClaudeStatusLine.UserCommandTimeout);

    internal static ProcessStartInfo UserCommand(string command, string? folder)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", command }, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        if (folder is not null && HostPath.NormalizePosix(folder) is not null && Directory.Exists(folder)) start.WorkingDirectory = folder;
        return start;
    }

    // ---- the settings that name it ----

    /// <summary>
    /// The command an agent is given for its status line, which it runs through a shell: the helper by its full path, quoted, with the folder it
    /// unpacks its libraries in, so that nothing of SicTerm's is left elsewhere in the user's home.
    /// </summary>
    internal static string CommandFor(string helper, string tool, string? extractFolder) =>
        (extractFolder is null ? "" : LaunchVariables.ExtractFolder + "=" + Quote(extractFolder) + " ") + Quote(helper) + " " + Command + (tool == "agy" ? " --agent " + AgyStatusLine.AgentArgument : "");

    /// <summary>The command a sub-agent's hook runs there, named by <paramref name="kind"/> (<see cref="TeamLaunch.HookCommand"/>).</summary>
    internal static string HookFor(string helper, string kind, string? extractFolder) =>
        (extractFolder is null ? "" : LaunchVariables.ExtractFolder + "=" + Quote(extractFolder) + " ") + Quote(helper) + " hook " + kind;

    /// <summary>One word of a POSIX shell's.</summary>
    internal static string Quote(string text) => "'" + text.Replace("'", """'\''""") + "'";

    /// <summary>
    /// Writes the settings a pane's agent is started with (<c>--settings</c>), the user's own status line kept but for its command, in SicTerm's
    /// state folder in the user's home, which the user alone can read. With <see cref="LinuxLaunchPlan.Briefs"/>, they have the
    /// hooks that report a sub-agent's turns as well, and with <see cref="LinuxLaunchPlan.Light"/> the light theme. Null when it cannot be written, with why.
    /// </summary>
    internal static string? WriteSettings(LinuxLaunchPlan plan, IHostSide side, string helper, out string? problem)
    {
        problem = null;
        if (plan.ToolId is not ("claude" or "agy")) return null;
        try
        {
            if (side.Home is not { } home) { problem = "The user has no home folder."; return null; }
            var unpacks = Environment.GetEnvironmentVariable(LaunchVariables.ExtractFolder) is { Length: > 0 } extract ? extract : null;
            var settings = plan.StatusLinePane is null ? null : ClaudeStatusLine.SettingsJson(CommandFor(helper, plan.ToolId, unpacks),
                plan.ToolId == "agy" ? AgyStatusLine.UserStatusLine(plan.HistoryDirectory) : ClaudeStatusLine.UserStatusLine(plan.HistoryDirectory, plan.WorkingDirectory));
            if (plan is { Briefs: not null, ToolId: "claude" }) settings = TeamLaunch.ClaudeChildSettings(settings, HookFor(helper, "stop", unpacks), HookFor(helper, "stop-failure", unpacks));
            if (plan.Light == true && LightLaunch.For(new(plan.AgentId, plan.ToolId, plan.Executable, [.. plan.Arguments], plan.HistoryDirectory, Tool: plan.ToolId), plan.WorkingDirectory, _ => null, out _, home)?.Setting is { } setting)
                settings = LightLaunch.Add(settings, setting.Key, setting.Value);
            if (settings is null) return null;
            var name = ClaudeStatusLine.SettingsFile(settings, plan.ToolId == "agy" ? AgyStatusLine.SettingsPrefix : ClaudeStatusLine.SettingsPrefix);
            using var folder = side.OpenState(SettingsFolder, create: true);
            folder.Keep(name, Encoding.UTF8.GetBytes(settings));
            return HostWork.StateOf(home) + "/" + SettingsFolder + "/" + name;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { problem = exception.Message; return null; }
    }

    /// <summary>The settings' folder in SicTerm's state folder.</summary>
    internal const string SettingsFolder = "limits";
}
