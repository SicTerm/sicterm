using System.Text.Json;
using System.Text.RegularExpressions;
using Sic.Core.Hosts;

namespace Sic.Core.Agents;

/// <summary>What SicTerm asks of a distribution's agents. <paramref name="Drives"/> is the folder the Windows drives are mounted in, where that is known.</summary>
public sealed record AgentProbeRequest(string? Drives = null, IReadOnlyList<AgentProbeTool>? Configured = null);

/// <summary>An executable the settings already name for a tool.</summary>
public sealed record AgentProbeTool(string ToolId, string Executable);

/// <summary>What was found of one tool.</summary>
/// <param name="Status">One of the constants.</param>
/// <param name="HistoryHome">Where the tool keeps its history there, found or not.</param>
/// <param name="Executable">The full path it is started by.</param>
/// <param name="Resolved">The file that leads to, its links followed.</param>
/// <param name="Version">Its version, as its files give it: it is not started to be asked.</param>
/// <param name="Diagnostic">Why it was not found, or what was passed over.</param>
/// <param name="ConfiguredMissing">Nothing is at the path the settings name.</param>
public sealed record AgentProbeResult(string ToolId, string Status, string HistoryHome, string? Executable = null, string? Resolved = null, string? Version = null,
    string? Diagnostic = null, bool? ConfiguredMissing = null)
{
    public const string Found = "found";
    public const string Missing = "missing";
    /// <summary>There is one among the distribution's own programs, or the settings name one, but it is Windows', which does not run as an agent of the distribution.</summary>
    public const string WindowsOnly = "windows";

    [System.Text.Json.Serialization.JsonIgnore] public bool IsFound => Status == Found;
}

/// <summary>A look at a distribution's agents that came to its end. <paramref name="Diagnostic"/> is of the look itself: which PATH it went by.</summary>
public sealed record AgentProbeReport(IReadOnlyList<AgentProbeResult> Tools, string? Diagnostic = null);

/// <summary>A file on the machine as a start needs to know it: where its links lead, whether it is a plain file this user can run, and its first bytes.</summary>
public sealed record LinuxFile(string Resolved, bool CanRun, bool IsWindowsProgram = false);

/// <summary>What <see cref="LinuxAgentProbe"/> asks of the machine it runs on.</summary>
public interface ILinuxMachine
{
    /// <summary>The user's home, from the account.</summary>
    string? Home { get; }

    /// <summary>The process's own environment.</summary>
    IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>Where Windows' drives, and anything else of Windows', are mounted.</summary>
    IReadOnlyList<string> WindowsMounts { get; }

    /// <summary>What is at a path; null when nothing is, or it cannot be looked at.</summary>
    LinuxFile? Look(string path);

    /// <summary>A small text file; null when it is not there, too long or not readable.</summary>
    string? ReadText(string path);

    /// <summary>The environment the user's own login shell gives a program, and what there is to say of how it was read; null for one that could not be read.</summary>
    Task<(IReadOnlyDictionary<string, string>? Environment, string? Diagnostic)> LoginEnvironmentAsync(CancellationToken cancellationToken);

    /// <summary>Why nothing can be kept in a folder of SicTerm's own there (<see cref="HostWork.StateProblem"/>); null when it can.</summary>
    string? StateProblem(string name);
}

/// <summary>
/// Finds a distribution's own agents, in the distribution. A tool is found when its name is a file on the PATH the user's login shell sets
/// that this user can run and that is Linux' own: WSL puts Windows' PATH behind it, where the Windows installs of the same tools are, and
/// those are passed over whichever way they are reached. OpenCode's own installer leaves it off a PATH it does not know how to set, so its folder
/// is looked in as well, after the PATH. An alias or a function is not a program, and nothing is started to be found but the shell. What the shell's environment holds stays here: SicTerm is told of the five tools and nothing else.
/// </summary>
public static partial class LinuxAgentProbe
{
    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat", ".ps1", ".com"];

    public static async Task<AgentProbeReport> RunAsync(ILinuxMachine machine, AgentProbeRequest request, CancellationToken cancellationToken = default)
    {
        var (login, diagnostic) = await machine.LoginEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        var environment = login ?? machine.Environment;
        if (login is null) diagnostic = (diagnostic is null ? "" : diagnostic + " ") + "The PATH is the bridge's own.";
        var home = HostPath.NormalizePosix(machine.Home) ?? throw new InvalidDataException("The user has no home folder.");
        var windows = new WindowsPlaces(machine.WindowsMounts, request.Drives);
        var folders = (environment.GetValueOrDefault("PATH") ?? "").Split(':').Select(HostPath.NormalizePosix).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var results = new List<AgentProbeResult>();
        foreach (var tool in WslAgentCatalog.Tools)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var own = InstallerFolder(tool, home);
            results.Add(Find(machine, windows, tool, request.Configured?.FirstOrDefault(entry => entry.ToolId == tool)?.Executable, own is null || folders.Contains(own) ? folders : [.. folders, own], HistoryHome(tool, home, environment)));
        }
        return new(results, diagnostic);
    }

    /// <summary>The folder a tool's own installer puts it in without its being on the PATH; null for a tool without one.</summary>
    private static string? InstallerFolder(string toolId, string home) => toolId == "opencode" ? (home == "/" ? "" : home) + "/.opencode/bin" : null;

    /// <summary>Where a tool keeps its history, by its variable when that is a full path and by its default otherwise.</summary>
    public static string HistoryHome(string toolId, string home, IReadOnlyDictionary<string, string> environment)
    {
        string? Set(string name) => HostPath.NormalizePosix(environment.GetValueOrDefault(name));
        string Under(string folder, string rest) => (folder == "/" ? "" : folder) + "/" + rest;
        return toolId switch
        {
            "claude" => Set("CLAUDE_CONFIG_DIR") ?? Under(home, ".claude"),
            "codex" => Set("CODEX_HOME") ?? Under(home, ".codex"),
            "agy" => Under(home, ".gemini/antigravity-cli"),
            "opencode" => Set("XDG_DATA_HOME") is { } data ? Under(data, "opencode") : Under(home, ".local/share/opencode"),
            "grok" => Set("GROK_HOME") ?? Under(home, ".grok"),
            _ => throw new ArgumentOutOfRangeException(nameof(toolId), toolId, "Not a tool SicTerm knows.")
        };
    }

    /// <summary>What keeps <paramref name="executable"/> from being started as a Linux agent now; null when nothing does. Asked again at every start.</summary>
    public static string? Problem(ILinuxMachine machine, string? executable, string? drives = null) =>
        Check(machine, new(machine.WindowsMounts, drives), executable, out _) switch
        {
            Verdict.Usable => null,
            Verdict.Windows => executable + " is a Windows program.",
            Verdict.NotRunnable => executable + " cannot be run.",
            _ => (string.IsNullOrEmpty(executable) ? "The agent's program" : executable) + " was not found."
        };

    /// <summary>
    /// Whether a full path is Windows' by its text: in one of the mounts that are Windows' (<see cref="WindowsMountsOf"/>), in a drive's folder
    /// under <paramref name="drives"/>, which may be the root itself, or named as a Windows program is.
    /// </summary>
    public static bool IsWindowsPath(string path, IReadOnlyList<string> mounts, string? drives) => new WindowsPlaces(mounts, drives).Holds(path) || HasWindowsExtension(path);

    private enum Verdict { Usable, Missing, NotRunnable, Windows }

    private static AgentProbeResult Find(ILinuxMachine machine, WindowsPlaces windows, string tool, string? configured, IReadOnlyList<string> folders, string historyHome)
    {
        string? passed = null;
        var (onlyWindows, configuredMissing) = (false, false);
        // A path the settings name comes first, and is held to the same rules. A bare name is what PATH is searched for anyway.
        var named = configured?.StartsWith('/') == true ? configured : null;
        // A folder of Windows' on the PATH is not searched: what is in it runs on Windows, and asking for each tool in each goes there and back.
        foreach (var candidate in (named is null ? [] : new[] { named }).Concat(folders.Where(folder => !windows.Holds(folder)).Select(folder => (folder == "/" ? "" : folder) + "/" + tool)))
        {
            var verdict = Check(machine, windows, candidate, out var file);
            if (verdict == Verdict.Usable) return new(tool, AgentProbeResult.Found, historyHome, candidate, file!.Resolved, VersionOf(machine, file.Resolved), passed, configuredMissing ? true : null);
            if (candidate == named && verdict == Verdict.Missing) configuredMissing = true;
            if (verdict == Verdict.Missing && candidate != named) continue;
            onlyWindows |= verdict == Verdict.Windows;
            passed ??= candidate + verdict switch { Verdict.Windows => " is a Windows program.", Verdict.NotRunnable => " cannot be run.", _ => " was not found." };
        }
        return new(tool, onlyWindows ? AgentProbeResult.WindowsOnly : AgentProbeResult.Missing, historyHome, Diagnostic: passed ?? (tool == "opencode" ? "Not on the login shell's PATH or in ~/.opencode/bin." : "Not on the login shell's PATH."), ConfiguredMissing: configuredMissing ? true : null);
    }

    private static Verdict Check(ILinuxMachine machine, WindowsPlaces windows, string? path, out LinuxFile? file)
    {
        file = null;
        if (HostPath.NormalizePosix(path) is not { } full || full != path) return Verdict.Missing;
        // By its text before anything is asked of it: a look at a drive goes to Windows and back.
        if (windows.Holds(full) || HasWindowsExtension(full)) return Verdict.Windows;
        file = machine.Look(full);
        if (file is null) return Verdict.Missing;
        if (HostPath.NormalizePosix(file.Resolved) is not { } resolved || windows.Holds(resolved) || HasWindowsExtension(resolved) || file.IsWindowsProgram) return Verdict.Windows;
        return file.CanRun ? Verdict.Usable : Verdict.NotRunnable;
    }

    private static bool HasWindowsExtension(string path) => WindowsExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The version an install's files give: a file named for it, as Claude Code's own installer keeps them, or the package.json of an npm
    /// package around it. Null when neither does.
    /// </summary>
    private static string? VersionOf(ILinuxMachine machine, string resolved)
    {
        if (VersionPattern().Match(resolved[(resolved.LastIndexOf('/') + 1)..]) is { Success: true } named) return named.Value;
        var folder = resolved;
        for (var level = 0; level < 4 && folder.LastIndexOf('/') is > 0 and var cut; level++)
        {
            folder = folder[..cut];
            if (machine.ReadText(folder + "/package.json") is not { } text) continue;
            try
            {
                using var package = JsonDocument.Parse(text);
                if (package.RootElement.ValueKind == JsonValueKind.Object && package.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
                    && VersionPattern().Match(version.GetString()!) is { Success: true } said) return said.Value;
            }
            catch (JsonException) { }
            return null;
        }
        return null;
    }

    [GeneratedRegex(@"\A[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}(?:[-+][0-9A-Za-z.-]{1,40})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    /// <summary>
    /// Whether a path is Windows' by where it lies: in one of the mounts the kernel lists as Windows', or in a drive's folder under the root
    /// SicTerm was told of, mounted or not.
    /// </summary>
    private sealed class WindowsPlaces(IReadOnlyList<string> mounts, string? drives)
    {
        private readonly IReadOnlyList<string> _mounts = [.. mounts.Select(HostPath.NormalizePosix).OfType<string>().Where(mount => mount != "/")];
        private readonly string? _drives = HostPath.NormalizePosix(drives) is { } root ? root == "/" ? "/" : root + "/" : null;

        public bool Holds(string path) => _mounts.Any(mount => path == mount || path.StartsWith(mount + "/", StringComparison.Ordinal))
            || _drives is not null && path.StartsWith(_drives, StringComparison.Ordinal) && path.Length > _drives.Length && char.IsAsciiLetter(path[_drives.Length])
            && (path.Length == _drives.Length + 1 || path[_drives.Length + 1] == '/');
    }

    /// <summary>
    /// The mounts of <c>/proc/self/mountinfo</c> that are Windows': WSL shares its drives, and whatever else of Windows' it shows, over 9P or
    /// virtiofs, which nothing of a distribution's own is on.
    /// </summary>
    public static IReadOnlyList<string> WindowsMountsOf(string mountInfo)
    {
        var mounts = new List<string>();
        foreach (var line in mountInfo.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var end = Array.IndexOf(fields, "-");
            // Before the hyphen the mount's own fields, its folder the fifth; after it the file system and what is mounted.
            if (end < 5 || end + 1 >= fields.Length || fields[end + 1] is not ("9p" or "drvfs" or "virtiofs")) continue;
            if (HostPath.NormalizePosix(Unescape(fields[4])) is { } folder) mounts.Add(folder);
        }
        return mounts;
    }

    /// <summary>The file system of the mount numbered <paramref name="id"/> in <c>/proc/self/mountinfo</c>; null when it is not in it.</summary>
    internal static string? FileSystemOf(string mountInfo, ulong id)
    {
        foreach (var line in mountInfo.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 0 && ulong.TryParse(fields[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number == id
                && Array.IndexOf(fields, "-") is >= 5 and var end && end + 1 < fields.Length) return fields[end + 1];
        }
        return null;
    }

    /// <summary>A field of the mount table, whose spaces, tabs, line ends and backslashes are written in octal.</summary>
    private static string Unescape(string field) => OctalPattern().Replace(field, match => ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString());

    [GeneratedRegex(@"\\([0-3][0-7]{2})", RegexOptions.CultureInvariant)]
    private static partial Regex OctalPattern();
}
