using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Limits;
using Sic.Core.Sessions;
using Sic.Core.Shell;

namespace Sic.Core.Teams;

/// <summary>What a run of <c>codex queue</c> did. Queued is no more than that: only the session file shows that Codex took the message (<see cref="CodexSessionLog"/>).</summary>
public enum CodexQueueOutcome
{
    Queued,
    /// <summary>Codex refused it: nothing is in its queue.</summary>
    Refused,
    /// <summary>It may be in the queue or not: the time ran out, or Codex answered in words not known.</summary>
    Unknown
}

/// <summary>What came of taking a message back from Codex's queue.</summary>
public enum CodexTakeBack
{
    TakenBack,
    /// <summary>It is not in the queue: a turn took it, or it never was there.</summary>
    NotThere,
    /// <summary>Codex did not say.</summary>
    Unknown
}

/// <summary>The Codex program a pane runs, and the variable that names its home (<see cref="AgentLaunchBuilder.HistoryVariable"/>; a null value takes it away).</summary>
public sealed record CodexProgram(string Path, KeyValuePair<string, string?> Home)
{
    /// <summary>
    /// The Codex that runs under a pane's shell, by its own process: whatever name, alias or script the launch went through, it is the same file. The one nearest
    /// the shell, since Codex starts itself again for its own work; null when there is none, or two as near.
    /// </summary>
    /// <param name="processes">Every process's parent and image name (<see cref="PaneOrigin.Snapshot"/>).</param>
    /// <param name="image">The file a process runs; null when that cannot be read.</param>
    internal static string? Under(int shell, IReadOnlyDictionary<int, (int Parent, string Image)> processes, Func<int, string?> image)
    {
        var level = new List<int> { shell };
        var seen = new HashSet<int>(level);
        while (level.Count > 0)
        {
            var found = level.Where(id => processes.TryGetValue(id, out var process) && process.Image.Equals("codex.exe", StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count > 0) return found.Count == 1 ? CodexQueue.Resolve(image(found[0])) : null;
            level = [.. processes.Where(entry => level.Contains(entry.Value.Parent) && seen.Add(entry.Key)).Select(entry => entry.Key)];
        }
        return null;
    }

    /// <summary>The Codex running under <paramref name="shell"/> now, with <paramref name="agent"/>'s home, as the pane was given it; null when it cannot be told.</summary>
    public static CodexProgram? Of(int shell, AgentDefinition agent)
    {
        if (!OperatingSystem.IsWindows() || agent.Host is not null) return null;
        try { return Under(shell, PaneOrigin.Snapshot(), Image) is { } path ? new(path, AgentLaunchBuilder.HistoryVariable(agent)) : null; }
        catch (Exception exception) when (exception is Win32Exception or InvalidDataException) { return null; }

        static string? Image(int id)
        {
            try { using var process = Process.GetProcessById(id); return process.MainModule?.FileName; }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or ArgumentException) { return null; }
        }
    }
}

/// <summary>
/// <c>codex queue</c>: leaves a message for a session, which the Codex that has the session open takes once it is at rest. Run as the pane's own program with its
/// home, its arguments as a list and no shell, without a window and for a limited time. Never logs what the command printed.
/// </summary>
public static partial class CodexQueue
{
    /// <summary>How long one run may take. Runs took 0.5 to 0.7 s with Codex 0.180.0; a slow disk or a virus scan gets twenty times that.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(15);

    private const int MaxOutput = 64 * 1024;

    /// <summary>
    /// Whether SicTerm can run <paramref name="path"/> with no shell: a program by its full path on this PC's own disk, never a script, and never one
    /// on a share, however its separators are written, or on a drive letter that stands for one.
    /// </summary>
    internal static bool Runs(string path)
    {
        if (WindowsFolders.IsNetwork(path) || !Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        try { return !WindowsFolders.IsNetwork(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>
    /// The Codex program a path names, as it is run: its full path with every link on the way followed, since Codex's own installer puts its
    /// folder behind two, and only when that is a <c>codex.exe</c> SicTerm runs (<see cref="Runs"/>). Null for any other.
    /// </summary>
    internal static string? Resolve(string? path) =>
        path is not null && Runs(path) && Followed(path) is { } target && Runs(target) && Path.GetFileName(target).Equals("codex.exe", StringComparison.OrdinalIgnoreCase) ? target : null;

    /// <summary>The most links followed on the way to one file, so that links leading to each other end somewhere.</summary>
    private const int MostLinks = 32;

    /// <summary>
    /// <paramref name="path"/> with its links followed, from the top of its drive down; what is not there is left as it is written. Null when one
    /// leads to a share, which is not looked at, or is of a kind that names no target.
    /// </summary>
    private static string? Followed(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            for (var links = 0; links <= MostLinks; links++)
            {
                if (WindowsFolders.IsNetwork(full) || Path.GetPathRoot(full) is not { Length: > 0 } root) return null;
                var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
                var (at, led) = (root, false);
                for (var index = 0; index < parts.Length; index++)
                {
                    at = Path.Combine(at, parts[index]);
                    FileSystemInfo entry = index < parts.Length - 1 ? new DirectoryInfo(at) : new FileInfo(at);
                    if (entry.LinkTarget is null)
                    {
                        // Not by whether it exists, which says no of a folder at the path's end. What is not there has no attributes, given as -1.
                        if (entry.Attributes is var has && (int)has != -1 && has.HasFlag(FileAttributes.ReparsePoint)) return null;
                        continue;
                    }
                    if (entry.ResolveLinkTarget(returnFinalTarget: false)?.FullName is not { } target) return null;
                    (full, led) = (Path.GetFullPath(Path.Combine([target, .. parts[(index + 1)..]])), true);
                    break;
                }
                if (!led) return full;
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// The Codex that takes a wake back when none runs in the pane any more: the agent's own, as SicTerm finds it now (<paramref name="own"/>),
    /// which is the one the session is resumed with. What a record says was run is no more than a name, which anything could have put there. It
    /// is taken only where the agent's own is npm's script for Codex, and it is the very file that script comes to run (<see cref="Packaged"/>).
    /// Null when the agent's own is not found, and nothing is run then.
    /// </summary>
    /// <param name="exists">Whether a script is there (tests); null to look on the disk.</param>
    internal static string? Own(string? recorded, IEnumerable<string> own, Func<string, bool>? exists = null)
    {
        var named = Resolve(recorded);
        foreach (var program in own)
        {
            if (Resolve(program) is { } exe) return exe;
            if (named is not null && Packaged(program, exists ?? File.Exists).Contains(named, StringComparer.OrdinalIgnoreCase)) return named;
        }
        return null;
    }

    /// <summary>What the package's launcher calls this PC's kinds of processor: its package for each, and the folder in that.</summary>
    private static readonly (string Package, string Target)[] Platforms = [("codex-win32-x64", "x86_64-pc-windows-msvc"), ("codex-win32-arm64", "aarch64-pc-windows-msvc")];

    /// <summary>
    /// The files npm's script for Codex, <c>codex.cmd</c> or <c>codex.ps1</c>, can come to run, links followed: the script starts the launcher of
    /// the package <c>node_modules\@openai\codex</c> beside it, and that one the <c>vendor\&lt;target&gt;\bin\codex.exe</c> of the platform's package
    /// within it, or its own (bin/codex.js of Codex 0.180.0). None for any other script or one that is not there, and never a file of another package or name.
    /// </summary>
    private static IEnumerable<string> Packaged(string script, Func<string, bool> exists)
    {
        if (WindowsFolders.IsNetwork(script) || !Path.IsPathFullyQualified(script)
            || !(Path.GetFileName(script).Equals("codex.cmd", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(script).Equals("codex.ps1", StringComparison.OrdinalIgnoreCase))
            // The way there first: a folder on it that leads to a share is not looked into, not even for whether the script is there.
            || Followed(script) is not { } real || !exists(real)
            // By the folder it is run from, which is what the script itself goes by.
            || Path.GetDirectoryName(script) is not { } folder || Followed(Path.Combine(folder, "node_modules", "@openai", "codex")) is not { } package) return [];
        return Platforms.SelectMany(platform => new[] { Path.Combine(package, "node_modules", "@openai", platform.Package), package }
            .Select(from => Resolve(Path.Combine(from, "vendor", platform.Target, "bin", "codex.exe")))).OfType<string>()
            // A link in it could lead out of the package again.
            .Where(file => TeamWorktrees.IsUnderRoot(file, package));
    }

    /// <summary>
    /// Where the agent's program is: the file detection found (<paramref name="found"/>), then the command itself when it is a full path, or its
    /// program and npm's scripts for it on this process's Path. Reads the disk, so not on the window's thread.
    /// </summary>
    /// <param name="found">
    /// As PowerShell gave it, by its full path whichever way it came upon it. It counts only when it is the command itself, or lies in a folder the Path gives by its full path
    /// (<see cref="PathList.Holds"/>): it may have been found through a <c>.</c> on the Path, in the folder SicTerm runs in, where anything could lie.
    /// </param>
    /// <param name="path">The Path to look on; null for this process's.</param>
    public static IReadOnlyList<string> ProgramsOf(AgentDefinition agent, string? found = null, string? path = null) => ProgramsOf(agent, found, path, File.Exists);

    /// <param name="exists">Whether a file is there, asked only of one whose way there was followed and leads to no share.</param>
    internal static IReadOnlyList<string> ProgramsOf(AgentDefinition agent, string? found, string? path, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var command = agent.Executable.Trim();
        var programs = new List<string?>();
        if (found is not null && (found.Equals(command, StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(command) || PathList.Holds(path, found))) programs.Add(found);
        if (Path.IsPathFullyQualified(command)) programs.Add(command);
        else if (command.Length > 0 && command.IndexOfAny(['\\', '/', ':']) < 0)
            programs.AddRange((Path.HasExtension(command) ? [""] : (string[])[".exe", ".cmd", ".ps1"]).Select(extension => PathList.Find(command + extension, path, exists: file => !WindowsFolders.IsNetwork(file) && Followed(file) is { } real && exists(real))));
        return [.. programs.OfType<string>().Where(program => program.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    internal static ProcessStartInfo StartInfo(CodexProgram program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program.Path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            // Not a project's folder, whose own Codex settings would be read.
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in TeamVariables.Inherited) start.Environment.Remove(name);
        if (program.Home.Value is { } home) start.Environment[program.Home.Key] = home; else start.Environment.Remove(program.Home.Key);
        return start;
    }

    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime Written), bool> Known = new();

    /// <summary>
    /// Whether this Codex has the command as SicTerm calls it, by the command's own help; an older Codex answers with the help of the whole program. Asked once for
    /// each file, again once it was replaced. Null when it could not be asked.
    /// </summary>
    public static async Task<bool?> SupportedAsync(CodexProgram program, CancellationToken cancellationToken = default)
    {
        if (!Runs(program.Path)) return false;
        (string, long, DateTime) key;
        try { key = new FileInfo(program.Path) is { Exists: true } file ? (file.FullName, file.Length, file.LastWriteTimeUtc) : default; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        if (key == default) return null;
        if (Known.TryGetValue(key, out var known)) return known;
        if (await RunAsync(StartInfo(program, "queue", "--help"), TimeLimit, cancellationToken).ConfigureAwait(false) is not { } run) return null;
        return Known[key] = Offers(run.Exit, run.Output);
    }

    internal static bool Offers(int exit, string help) => exit == 0 && Usage().IsMatch(help) && ThreadOption().IsMatch(help) && MessageOption().IsMatch(help);

    /// <summary>Leaves <paramref name="message"/> for <paramref name="session"/>. Never run again for the same message: what is in the queue cannot be taken back.</summary>
    public static async Task<(CodexQueueOutcome Outcome, int? Exit)> SendAsync(CodexProgram program, string session, string message, CancellationToken cancellationToken = default)
    {
        if (!Runs(program.Path) || !AgentLaunchBuilder.IsExactSessionId("codex", session)) return (CodexQueueOutcome.Refused, null);
        return await SendAsync(StartInfo(program, "queue", "--thread", session, "--message", message), session, TimeLimit, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<(CodexQueueOutcome Outcome, int? Exit)> SendAsync(ProcessStartInfo start, string session, TimeSpan limit, CancellationToken cancellationToken)
    {
        var started = false;
        var run = await RunAsync(start, limit, cancellationToken, () => started = true).ConfigureAwait(false);
        return run is { } ended ? (Outcome(ended.Exit, ended.Output, ended.Error, session), ended.Exit) : (started ? CodexQueueOutcome.Unknown : CodexQueueOutcome.Refused, null);
    }

    /// <summary>What Codex 0.180.0 answers: the line that names the session it queued for, a wrong command line (2), or that it could not queue. Anything else is not known.</summary>
    internal static CodexQueueOutcome Outcome(int exit, string output, string error, string session) =>
        exit == 0 ? Queued().Match(output) is { Success: true } match && match.Groups[1].Value.Equals(session, StringComparison.OrdinalIgnoreCase) ? CodexQueueOutcome.Queued : CodexQueueOutcome.Unknown
        : exit == 2 || error.Contains("failed to queue session message", StringComparison.Ordinal) ? CodexQueueOutcome.Refused : CodexQueueOutcome.Unknown;

    /// <summary>
    /// Takes <paramref name="message"/> back from the queue of <paramref name="session"/>, found there by its exact words, over Codex's own interface for programs
    /// (<c>codex app-server</c>, thread/queue/list and thread/queue/delete; the command line has no such word). Codex answers whether it was still there, so a message is
    /// either taken back or taken, never both.
    /// </summary>
    public static async Task<CodexTakeBack> TakeBackAsync(CodexProgram program, string session, string message, CancellationToken cancellationToken = default)
    {
        if (!Runs(program.Path) || !AgentLaunchBuilder.IsExactSessionId("codex", session)) return CodexTakeBack.Unknown;
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            using var process = Process.Start(StartInfo(program, "app-server", "--stdio"));
            if (process is null) return CodexTakeBack.Unknown;
            ends.CancelAfter(TimeLimit);
            try
            {
                var unread = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ends.Token);
                var answer = await TakeBackAsync(process.StandardOutput, process.StandardInput, session, message, ends.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(ends.Token).ConfigureAwait(false);
                return answer;
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or JsonException or InvalidOperationException) { return CodexTakeBack.Unknown; }
            finally { ClaudeStatusLine.TryKillTree(() => { if (!process.HasExited) process.Kill(entireProcessTree: true); }); }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException) { return CodexTakeBack.Unknown; }
    }

    internal static async Task<CodexTakeBack> TakeBackAsync(TextReader from, TextWriter to, string session, string message, CancellationToken cancellationToken)
    {
        var asked = 0;
        if (await AskAsync("initialize", new() { ["clientInfo"] = new JsonObject { ["name"] = TeamLaunch.ServerName, ["version"] = "1" }, ["capabilities"] = new JsonObject { ["experimentalApi"] = true } }).ConfigureAwait(false) is null)
            return CodexTakeBack.Unknown;
        await WriteAsync(new() { ["method"] = "initialized" }).ConfigureAwait(false);
        string? cursor = null;
        // SicTerm's is among the few a session has; a queue with no end is not read to it.
        for (var page = 0; page < 10; page++)
        {
            if (await AskAsync("thread/queue/list", new() { ["threadId"] = session, ["cursor"] = cursor }).ConfigureAwait(false) is not { } list
                || TranscriptReader.Property(list, "data") is not { ValueKind: JsonValueKind.Array } queued) return CodexTakeBack.Unknown;
            foreach (var entry in queued.EnumerateArray())
            {
                if (TranscriptReader.Property(entry, "input") is not { ValueKind: JsonValueKind.Array } input || input.GetArrayLength() != 1 || TranscriptReader.Text(input[0], "text") is not { } queuedText
                    // One an earlier SicTerm put there may have other words, and has its id.
                    || queuedText != message && (CodexWake.IdOf(queuedText) is not { } wake || wake != CodexWake.IdOf(message))) continue;
                if (TranscriptReader.Text(entry, "id") is not { } id || await AskAsync("thread/queue/delete", new() { ["threadId"] = session, ["queuedSubmissionId"] = id }).ConfigureAwait(false) is not { } deleted)
                    return CodexTakeBack.Unknown;
                return TranscriptReader.Property(deleted, "deleted").ValueKind switch { JsonValueKind.True => CodexTakeBack.TakenBack, JsonValueKind.False => CodexTakeBack.NotThere, _ => CodexTakeBack.Unknown };
            }
            if ((cursor = TranscriptReader.Text(list, "nextCursor")) is null) return CodexTakeBack.NotThere;
        }
        return CodexTakeBack.Unknown;

        async Task WriteAsync(JsonObject line)
        {
            await to.WriteLineAsync(line.ToJsonString().AsMemory(), cancellationToken).ConfigureAwait(false);
            await to.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        // The answer's result; null for a refusal, or when the program ended. What else it says meanwhile is passed over.
        async Task<JsonElement?> AskAsync(string method, JsonObject parameters)
        {
            var id = ++asked;
            await WriteAsync(new() { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
            while (await from.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (TranscriptReader.Property(root, "id") is not { ValueKind: JsonValueKind.Number } number || !number.TryGetInt32(out var answered) || answered != id || TranscriptReader.Text(root, "method") is not null) continue;
                return TranscriptReader.Property(root, "result") is { ValueKind: JsonValueKind.Object } result ? result.Clone() : null;
            }
            return null;
        }
    }

    /// <summary>One run to its end; null when it did not start, or was ended because its time was up.</summary>
    private static async Task<(int Exit, string Output, string Error)?> RunAsync(ProcessStartInfo start, TimeSpan limit, CancellationToken cancellationToken, Action? began = null)
    {
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            began?.Invoke();
            ends.CancelAfter(limit);
            try
            {
                process.StandardInput.Close();
                var (output, error) = (ReadAsync(process.StandardOutput, ends.Token), ReadAsync(process.StandardError, ends.Token));
                await Task.WhenAll(process.WaitForExitAsync(ends.Token), output, error).ConfigureAwait(false);
                return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException) { return null; }
            finally { ClaudeStatusLine.TryKillTree(() => { if (!process.HasExited) process.Kill(entireProcessTree: true); }); }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException) { return null; }

        // Read to the end, so the command is never held up, and only its beginning kept.
        static async Task<string> ReadAsync(StreamReader from, CancellationToken stop)
        {
            var (kept, buffer) = (new StringBuilder(), new char[4096]);
            while (await from.ReadAsync(buffer, stop).ConfigureAwait(false) is > 0 and var count)
                if (kept.Length < MaxOutput) kept.Append(buffer, 0, count);
            return kept.ToString();
        }
    }

    [GeneratedRegex(@"^\s*Usage:\s+codex(?:\.exe)?\s+queue\s", RegexOptions.CultureInvariant | RegexOptions.Multiline)] private static partial Regex Usage();
    [GeneratedRegex(@"^\s+--thread\s+<", RegexOptions.CultureInvariant | RegexOptions.Multiline)] private static partial Regex ThreadOption();
    [GeneratedRegex(@"^\s+--message\s+<", RegexOptions.CultureInvariant | RegexOptions.Multiline)] private static partial Regex MessageOption();
    [GeneratedRegex(@"^Queued message \S+ for thread ([0-9a-fA-F-]{36})\.\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline)] private static partial Regex Queued();
}
