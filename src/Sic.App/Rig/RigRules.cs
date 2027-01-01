#if SICTERM_TEST_RIG || SIC_RIG_SHARED
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sic.Rig;

/// <summary>
/// Submits what was typed into the box of an agent at rest: Enter, pressed again only while the agent has reported nothing since. The
/// first report of work, a prompt or an error ends it, looked at right before every press with nothing awaited between, so an Enter
/// meant for the text never answers a prompt that has come up. Made, and fed reports, on one thread.
/// </summary>
internal sealed class RigEnter(Func<bool> running)
{
    public const string Working = "working", Blocked = "blocked", Error = "error";
    /// <summary>Ends with no report of the agent's: its pane stopped; it was not at rest before any Enter; it stayed silent.</summary>
    public const string Stopped = "stopped", NotAtRest = "not at rest", Silent = "silent";

    private readonly TaskCompletionSource<string> _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The first state reported that is not rest; null while there is none.</summary>
    public string? Seen => _seen.Task.IsCompletedSuccessfully ? _seen.Task.Result : null;

    public void Reported(string state)
    {
        if (state.ToLowerInvariant() is Working or Blocked or Error) _seen.TrySetResult(state.ToLowerInvariant());
    }

    /// <summary>
    /// Types (<paramref name="type"/>, null for nothing), waits <paramref name="pause"/>, and presses Enter; again after each
    /// <paramref name="retry"/> of silence, up to <paramref name="retries"/> times, with <paramref name="last"/> for a report after the last.
    /// </summary>
    public async Task<(string Outcome, int Presses)> SubmitAsync(Func<Task>? type, Func<Task> press, TimeSpan pause, TimeSpan retry, int retries, TimeSpan last)
    {
        if (Seen is not null) return (NotAtRest, 0);
        if (type is not null)
        {
            await type();
            await Task.WhenAny(_seen.Task, Task.Delay(pause));
        }
        for (var presses = 0; ; presses++)
        {
            if (Seen is { } state) return (presses == 0 ? NotAtRest : state, presses);
            if (!running()) return (Stopped, presses);
            if (presses > retries) return (Silent, presses);
            await press();
            await Task.WhenAny(_seen.Task, Task.Delay(presses < retries ? retry : last));
        }
    }
}

/// <summary>
/// The isolated live test rig's rules, one copy shared by the three places that hold them: the rig build of SicTerm
/// (<c>-p:SicTermTestRig=true</c>, which checks its command line with them), the driver (tests\Sic.RigDriver, which makes the
/// pipe name and the scratch folders) and the tests. No release build compiles this file: Sic.App.csproj leaves the Rig folder
/// out unless SicTermTestRig is true, and scripts\Build-Release.ps1 refuses a publish that carries any rig marker.
/// </summary>
internal static class RigRules
{
    /// <summary>The rig pipe's name is this prefix and <see cref="PipeHexLength"/> lower-case hex digits, 128 random bits.</summary>
    public const string PipePrefix = "sic-rig-";
    public const int PipeHexLength = 32;

    /// <summary>What a quit's line in the log begins with, followed by how many panes did not end when they were asked to.</summary>
    public const string QuitForced = "rig: quit ended by force: ";
    /// <summary>What the line after it begins with, followed by how many agents did not end when they were asked to and were ended by their supervisor in a distribution.</summary>
    public const string QuitByHost = "rig: quit ended by the distribution: ";

    /// <summary>The run's outcomes, as the driver writes them and the live matrix scenarios read them.</summary>
    public const string Pass = "PASS", Fail = "FAIL", Blocked = "BLOCKED", Quota = "QUOTA", Timeout = "TIMEOUT";

    /// <summary>
    /// Variables a parent pane, SicTerm or Claude Code may have left in the driver's environment, cleared before the rig starts,
    /// besides every name that starts with one of <see cref="ScrubbedPrefixes"/>: so a rig started from inside a SicTerm pane never
    /// hands that pane's pipe or token down, and Claude Code's child-session mark never turns transcript saving off in the rig's panes.
    /// </summary>
    public static readonly IReadOnlyList<string> ScrubbedVariables =
    [
        "SIC_PANE", "SIC_PIPE", "SIC_TOKEN", "SIC_DATA",
        "SICTERM_PANE", "SICTERM_PIPE", "SICTERM_TOKEN", "SICTERM_DATA",
        "CLAUDE_CODE_SUBAGENT", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_CHILD_SESSION"
    ];

    /// <summary>Every variable whose name starts with one of these, case aside, is cleared too (CLAUDE_CONFIG_DIR, SICTERM_PIPE, ...).</summary>
    public static readonly IReadOnlyList<string> ScrubbedPrefixes = ["SIC_", "SICTERM_", "CLAUDE_"];

    /// <summary>Whether the driver clears <paramref name="name"/> before it starts the rig.</summary>
    public static bool IsScrubbed(string name) =>
        ScrubbedVariables.Contains(name, StringComparer.OrdinalIgnoreCase) || ScrubbedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>The delegation tools a scenario's allowlist may name: SicTerm's team tools, bare or as Claude Code names them.</summary>
    public static readonly IReadOnlyList<string> DelegationTools = ["checkpoint", "close", "end_turn", "limits", "ls", "read", "search", "send", "show", "spawn", "tasks", "wait"];
    private const string McpToolPrefix = "mcp__sicterm__";

    /// <summary>
    /// The delegation tools that reach SicTerm over its control pipe, as methods of the same names, where the rig build refuses any
    /// its allowlist leaves out (MainWindow.Teams.cs, TeamCallAsync).
    /// </summary>
    public static readonly IReadOnlyList<string> GatedTools = ["checkpoint", "close", "end_turn", "ls", "read", "send", "spawn", "tasks", "wait"];

    /// <summary>
    /// The delegation tools sic.exe answers from SicTerm's files by itself, without the pipe (search, show, limits), which the rig
    /// therefore cannot refuse. An allowlist must name every one of them, or it is refused as unsupported: an allowlist that
    /// leaves one out would promise a refusal nothing carries out.
    /// </summary>
    public static readonly IReadOnlyList<string> UngatedTools = ["limits", "search", "show"];

    /// <summary>The tool's bare name: <c>mcp__sicterm__spawn</c> is <c>spawn</c>.</summary>
    public static string BareTool(string tool) => tool.StartsWith(McpToolPrefix, StringComparison.Ordinal) ? tool[McpToolPrefix.Length..] : tool;

    /// <summary>
    /// Why the rig cannot enforce <paramref name="tools"/>, or null when it can: well formed (<see cref="CheckToolAllowlist"/>) and
    /// naming every one of <see cref="UngatedTools"/>.
    /// </summary>
    public static string? CheckEnforceableAllowlist(IReadOnlyList<string?>? tools)
    {
        if (CheckToolAllowlist(tools) is { } refused) return refused;
        if (tools is null) return null;
        var bare = tools.Select(tool => BareTool(tool!)).ToHashSet(StringComparer.Ordinal);
        var missing = UngatedTools.Where(tool => !bare.Contains(tool)).ToList();
        return missing.Count == 0 ? null
            : "unsupported: the tool allowlist leaves out " + string.Join(", ", missing) + ", which sic.exe answers without SicTerm, so the rig cannot refuse them; name them, or leave the allowlist out.";
    }

    /// <summary>
    /// Whether a call of <paramref name="method"/> over the control pipe may go on under <paramref name="allowlist"/> (bare names):
    /// always with no allowlist, and always for what is not a delegation tool (hello, the Stop hooks, rules); otherwise only when
    /// the allowlist names it.
    /// </summary>
    public static bool ToolAllowed(IReadOnlySet<string>? allowlist, string method) =>
        allowlist is null || !GatedTools.Contains(method, StringComparer.Ordinal) || allowlist.Contains(method);

    /// <summary>
    /// Why the rig refuses to run on <paramref name="dataDirectory"/>, or null when it may: never SicTerm's own data folder or its
    /// legacy one under <paramref name="localAppData"/> (nor inside or above either); a folder named <c>data</c> whose parent is the
    /// run's scratch folder; <paramref name="temp"/> and <paramref name="tmp"/> both set to that scratch folder's <c>temp</c>; and no
    /// junction or link at or above any of the three.
    /// </summary>
    public static string? CheckRigLaunch(string dataDirectory, string? temp, string? tmp, string localAppData)
    {
        string data;
        try { data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return "The data folder is not a path."; }
        foreach (var production in ProtectedFolders(localAppData))
            if (Overlaps(production, data)) return "The rig never runs on SicTerm's own data folder (" + production + "), inside it or above it.";
        if (!string.Equals(Path.GetFileName(data), "data", StringComparison.OrdinalIgnoreCase)) return "The rig's data folder must be named data, inside the run's scratch folder.";
        var scratch = Path.GetDirectoryName(data);
        if (string.IsNullOrEmpty(scratch)) return "The rig's data folder has no scratch folder above it.";
        // The scratch folder too: never one of SicTerm's own folders, inside one or above one, and never %LOCALAPPDATA% itself or above
        // it, whose Temp is the system's (a data folder of %LOCALAPPDATA%\data would otherwise pass with the system TEMP).
        foreach (var production in ProtectedFolders(localAppData))
            if (Overlaps(production, scratch)) return "The rig's scratch folder (" + scratch + ") overlaps SicTerm's own data folder (" + production + ").";
        if (IsInside(scratch, localAppData)) return "The rig's scratch folder (" + scratch + ") is %LOCALAPPDATA% or above it; give the run a folder of its own.";
        var systemTemp = Path.Combine(localAppData, "Temp");
        var expected = Path.Combine(scratch, "temp");
        foreach (var (name, value) in new[] { ("TEMP", temp), ("TMP", tmp) })
        {
            if (string.IsNullOrWhiteSpace(value)) return name + " must be set to the run's scratch temp folder.";
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return name + " is not a path."; }
            if (string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetFullPath(systemTemp)), StringComparison.OrdinalIgnoreCase)) return name + " is the system's temp folder, never the run's.";
            if (!string.Equals(full, expected, StringComparison.OrdinalIgnoreCase)) return name + " must be the run's scratch temp folder, " + expected + ".";
        }
        foreach (var path in new[] { data, temp!, tmp! })
            if (FindReparsePoint(path) is { } reparse) return "A junction or link lies at or above " + path + ": " + reparse;
        return null;
    }

    /// <summary>A fresh pipe name: <see cref="PipePrefix"/> and 128 random bits in lower-case hex.</summary>
    public static string NewPipeName() => PipePrefix + RandomNumberGenerator.GetHexString(PipeHexLength, lowercase: true);

    /// <summary>
    /// Whether <paramref name="name"/> is exactly <c>^sic-rig-[0-9a-f]{32}$</c>. Checked by hand, not with a regular expression,
    /// whose <c>$</c> also matches before a final newline.
    /// </summary>
    public static bool IsValidPipeName(string? name)
    {
        if (name is null || name.Length != PipePrefix.Length + PipeHexLength || !name.StartsWith(PipePrefix, StringComparison.Ordinal)) return false;
        for (var i = PipePrefix.Length; i < name.Length; i++) if (name[i] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    /// <summary>
    /// The first of <paramref name="path"/> and its ancestors, up to the drive's root, that exists and is a reparse point (a
    /// junction, a symbolic link, a mount point, a cloud placeholder); null when none is. Stricter than looking inside the
    /// scratch folder alone: a junction above it would move the whole run somewhere else just as well.
    /// </summary>
    public static string? FindReparsePoint(string path)
    {
        string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                if ((Directory.Exists(current) || File.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return current;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A path that cannot be looked at cannot be vouched for.
                return current;
            }
            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent == current) break;
            current = parent;
        }
        return null;
    }

    // ---- the shared workspace ----

    /// <summary>
    /// The file that marks a folder as the rig's shared workspace (the driver's <c>--workspace</c>, the rig build's
    /// <c>--rig-workspace</c>): the driver writes it into a folder it made or found empty, and clears only a folder that holds it.
    /// </summary>
    public const string WorkspaceMarker = ".sicterm-rig-workspace";

    /// <summary>
    /// <paramref name="given"/> as Windows will read it, or an <see cref="ArgumentException"/> naming <paramref name="what"/>: a
    /// fully qualified plain drive path (no UNC share, no <c>\\?\</c> or <c>\\.\</c> device prefix, no alternate data stream, no
    /// wildcard, no NUL, soft hyphen or control character, no part ending in a dot or space), made full, each part that exists
    /// replaced by its name on disk (a part that exists under another name, such as an 8.3 short name, is refused), and no
    /// junction, link or other reparse point at any part that exists, from the drive's root down. Only then is it compared as text.
    /// </summary>
    public static string ResolveSafePath(string given, string what)
    {
        if (string.IsNullOrWhiteSpace(given)) throw new ArgumentException(what + " is empty.");
        if (!string.Equals(given, given.Trim(), StringComparison.Ordinal)) throw new ArgumentException(what + " ('" + given + "') starts or ends with white space.");
        if (given.IndexOfAny(['*', '?', '[', ']']) >= 0) throw new ArgumentException(what + " (" + given + ") holds a wildcard character (* ? [ ]).");
        if (given.Any(character => character < ' ' || character == '\u00AD')) throw new ArgumentException(what + " holds a NUL, control character or soft hyphen.");
        if (given.IndexOfAny(['"', '<', '>', '|']) >= 0) throw new ArgumentException(what + " (" + given + ") holds a character no folder name has.");
        if (given.Length < 3 || !char.IsAsciiLetter(given[0]) || given[1] != ':' || given[2] is not ('\\' or '/'))
            throw new ArgumentException(what + " (" + given + ") is not a full drive path; give one such as C:\\folder (never a UNC, device or relative path).");
        if (given.IndexOf(':', 2) >= 0) throw new ArgumentException(what + " (" + given + ") names an alternate data stream.");
        CheckLocalDrive(given[..2].ToUpperInvariant(), what, given);
        foreach (var part in given.Split('\\', '/'))
        {
            if (part.Length == 0 || part is "." or "..") continue;
            if (part.EndsWith('.') || part.EndsWith(' ')) throw new ArgumentException(what + " ('" + given + "') has a part ending in a dot or space ('" + part + "'), which Windows drops.");
        }
        // Made full by hand, never by Path.GetFullPath, which expands an 8.3 short name to its long one and would hide it from the walk below.
        var parts = new List<string>();
        foreach (var part in given[3..].Split('\\', '/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }
        var full = given[..2].ToUpperInvariant() + "\\" + string.Join('\\', parts);
        if (full.Length > short.MaxValue) throw new ArgumentException(what + " is longer than any path Windows takes.");
        var current = full[..3];
        var exists = true;
        var search = new EnumerationOptions { MatchType = MatchType.Simple, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        foreach (var part in parts)
        {
            if (exists)
            {
                string[] found;
                try { found = Directory.GetFileSystemEntries(current, part, search); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw new ArgumentException(what + " (" + full + ") cannot be looked at, at " + current + ": " + exception.Message); }
                if (found.Length == 1)
                {
                    current = found[0];
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException(what + " (" + full + ") is at or under a junction or link: " + current);
                    if (!Directory.Exists(current)) throw new ArgumentException(what + " (" + full + ") runs through a file, not a folder: " + current);
                    continue;
                }
                if (found.Length > 1) throw new ArgumentException(what + " (" + full + ") is ambiguous at '" + part + "'.");
                // There, yet not found by its name: another name for it, such as an 8.3 short name, which a comparison of text would miss.
                var alias = Path.Combine(current, part);
                if (Directory.Exists(alias) || File.Exists(alias)) throw new ArgumentException(what + " (" + full + ") names " + part + " by another name than its own (an 8.3 short name?); give the full long path.");
                exists = false;
            }
            current = Path.Combine(current, part);
        }
        return current;
    }

    /// <summary>
    /// Refuses <paramref name="drive"/> (such as <c>C:</c>) unless it is a fixed local volume of its own: never a mapped network
    /// share, a removable or optical drive, or a drive substituted for a folder (<c>subst</c>), whose paths name another folder
    /// than their text does and would slip past every comparison with a protected folder. <paramref name="driveType"/> and
    /// <paramref name="dosDevice"/> stand in for the system's answers in the tests.
    /// </summary>
    public static void CheckLocalDrive(string drive, string what, string given, Func<string, DriveType>? driveType = null, Func<string, string?>? dosDevice = null)
    {
        DriveType type;
        try { type = driveType is null ? new DriveInfo(drive).DriveType : driveType(drive); }
        catch (ArgumentException) { type = DriveType.Unknown; }
        if (type != DriveType.Fixed) throw new ArgumentException(what + " (" + given + ") is on " + drive + ", which is not a fixed local drive (" + type + "); give a folder on one.");
        var device = dosDevice is null ? DosDevice(drive) : dosDevice(drive);
        if (device is null || !device.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(what + " (" + given + ") is on " + drive + ", a drive substituted for a folder (" + device + "); give the folder's own path.");
    }

    /// <summary>What <paramref name="drive"/> (such as <c>C:</c>) names: <c>\Device\HarddiskVolume3</c> for a volume, <c>\??\C:\folder</c> for a subst drive; null when unknown.</summary>
    private static string? DosDevice(string drive)
    {
        var buffer = new char[1024];
        var length = QueryDosDeviceW(drive, buffer, (uint)buffer.Length);
        if (length == 0) return null;
        var text = new string(buffer, 0, (int)length);
        var end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    /// <summary>A full drive path as its volume's device names it (<c>\Device\HarddiskVolume3\Users</c>): two drive letters for one volume give the same form.</summary>
    private static string? DeviceForm(string full) =>
        full.Length >= 2 && full[1] == ':' && DosDevice(full[..2].ToUpperInvariant()) is { } device && device.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)
            ? Path.TrimEndingDirectorySeparator(device + full[2..])
            : null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, char[] buffer, uint size);

    /// <summary>
    /// The folders a shared workspace never is, lies in or holds: SicTerm's own data folders (<see cref="ProtectedFolders"/>),
    /// its install folder (<c>%LOCALAPPDATA%\SicTerm</c>) and Antigravity's config, which holds SicTerm's plugin (<c>~\.gemini</c>).
    /// </summary>
    public static IEnumerable<string> WorkspaceProtectedFolders(string localAppData, string userProfile) =>
        [.. ProtectedFolders(localAppData), Path.Combine(localAppData, "SicTerm"), Path.Combine(userProfile, ".gemini")];

    /// <summary>
    /// Why <paramref name="given"/> cannot be the rig's shared workspace, or null when it can, with <paramref name="workspace"/> its
    /// resolved form (<see cref="ResolveSafePath"/>). Never a drive's root; never one of <see cref="WorkspaceProtectedFolders"/>,
    /// inside one or above one; never <paramref name="userProfile"/>, <paramref name="localAppData"/> or any of
    /// <paramref name="tempRoots"/> itself or above it (a dedicated folder inside the system temp is fine); never overlapping any of
    /// <paramref name="apart"/> (the run's data and scratch folders, the app's folder, the repository); no junction or link at or
    /// above it. With <paramref name="requireMarker"/>, it must exist and hold <see cref="WorkspaceMarker"/> as a plain file.
    /// </summary>
    public static string? CheckRigWorkspace(string given, string localAppData, string userProfile, IEnumerable<string?> tempRoots, IEnumerable<(string Name, string? Path)> apart, bool requireMarker, out string workspace)
    {
        workspace = "";
        try { workspace = ResolveSafePath(given, "The workspace"); }
        catch (ArgumentException exception) { return exception.Message; }
        catch (Exception exception) when (exception is NotSupportedException or PathTooLongException) { return "The workspace (" + given + ") is not a path: " + exception.Message; }
        if (workspace.Length <= 3) return "The workspace (" + workspace + ") is a drive's root; give a dedicated folder of its own.";
        // Compared in every form each side has: as given and made full, as resolved on disk, and as its volume's device names it.
        // Every folder compared must itself resolve (ResolveSafePath): a spelling that does not (\\?\, a UNC or subst path, a
        // trailing dot) refuses the workspace rather than being compared by its text. The machine's own folders are made full
        // first, which spells out an 8.3 name; the folders the run was given are taken exactly as given.
        try
        {
            var mine = Forms(workspace, "The workspace", expand: false);
            string? Overlapping(string other, string what, bool expand) => Forms(other, what, expand).FirstOrDefault(form => mine.Any(own => InsideText(own, form) || InsideText(form, own)));
            string? AtOrBelowMine(string other, string what) => Forms(other, what, expand: true).FirstOrDefault(form => mine.Any(own => InsideText(own, form)));
            foreach (var production in WorkspaceProtectedFolders(localAppData, userProfile))
                if (Overlapping(production, "A protected folder", expand: true) is not null) return "The workspace (" + workspace + ") is, holds or lies in " + production + ", which the rig never touches.";
            foreach (var (name, root) in new[] { ("the user profile", userProfile), ("%LOCALAPPDATA%", localAppData) }.Concat(tempRoots.Where(temp => !string.IsNullOrEmpty(temp)).Select(temp => ("the system temp folder", temp!))))
                if (AtOrBelowMine(root, name) is { } form) return "The workspace (" + workspace + ") is " + name + " (" + form + ") or above it; give a dedicated folder inside it, such as " + Path.Combine(root, "SicTerm-RigWorkspace") + ".";
            foreach (var (name, path) in apart)
            {
                if (string.IsNullOrEmpty(path)) return "The workspace cannot be kept apart from " + name + ", which is not known.";
                if (Overlapping(path, name, expand: false) is { } form) return "The workspace (" + workspace + ") overlaps " + name + " (" + form + ").";
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "The workspace cannot be checked against a folder that does not resolve safely: " + exception.Message;
        }
        if (FindReparsePoint(workspace) is { } reparse) return "The workspace (" + workspace + ") is at or under a junction or link: " + reparse;
        return requireMarker ? CheckWorkspaceMarker(workspace) : null;
    }

    /// <summary>
    /// Why <paramref name="workspace"/> is not a shared workspace the rig made, or null when it is: a folder that holds
    /// <see cref="WorkspaceMarker"/> as a plain file, neither a folder nor a junction or link.
    /// </summary>
    public static string? CheckWorkspaceMarker(string workspace)
    {
        if (!Directory.Exists(workspace)) return "The workspace (" + workspace + ") does not exist.";
        var marker = Path.Combine(workspace, WorkspaceMarker);
        try
        {
            if (!File.Exists(marker)) return "The workspace (" + workspace + ") holds no " + WorkspaceMarker + ", so it is not a workspace the rig made.";
            if ((File.GetAttributes(marker) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return "The workspace's " + WorkspaceMarker + " is not a plain file.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return "The workspace's " + WorkspaceMarker + " cannot be looked at: " + exception.Message; }
        return null;
    }

    /// <summary>
    /// <paramref name="path"/> resolved (<see cref="ResolveSafePath"/>; made full first when <paramref name="expand"/>, which spells
    /// out an 8.3 name), and as its volume's device names it (so a second drive letter for the same volume cannot slip past).
    /// Compared as text only, by <see cref="InsideText"/>: a drive form never matches a device form. Nothing is ever compared by a
    /// spelling that did not resolve.
    /// </summary>
    private static List<string> Forms(string path, string what, bool expand)
    {
        // Throws ArgumentException (or NotSupportedException, PathTooLongException) when the path does not resolve safely.
        var resolved = ResolveSafePath(expand ? Path.GetFullPath(path) : path, what);
        var forms = new List<string> { resolved };
        if (DeviceForm(resolved) is { } device) forms.Add(device);
        return forms;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="root"/> or lies inside it, both resolved (<see cref="ResolveSafePath"/>)
    /// and compared by their names on disk and by their volume's device: an <see cref="ArgumentException"/> when either does not
    /// resolve safely, never an answer from its text alone.
    /// </summary>
    public static bool IsInsideResolved(string root, string path, string what)
    {
        var roots = Forms(root, "The folder", expand: false);
        return Forms(path, what, expand: false).Any(form => roots.Any(own => InsideText(own, form)));
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or inside it, as text already full, case aside; a drive's root holds everything on it.</summary>
    private static bool InsideText(string root, string path) =>
        string.Equals(root, path, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root.EndsWith('\\') ? root : root + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>SicTerm's own data folder and its legacy one under <paramref name="localAppData"/>, which the rig never touches.</summary>
    public static IEnumerable<string> ProtectedFolders(string localAppData) =>
        [Path.Combine(localAppData, "SuperIntelligentChat"), Path.Combine(localAppData, "CommandCentral")];

    /// <summary>Whether either path is the other or inside it.</summary>
    public static bool Overlaps(string first, string second) => IsInside(first, second) || IsInside(second, first);

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or inside it, both made full, case aside.</summary>
    public static bool IsInside(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // A drive's root keeps its separator when trimmed (C:\), so it is not added twice.
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return string.Equals(fullRoot, fullPath, StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Why a scenario's tool allowlist is refused, or null when it names only delegation tools, each explicitly: never a wildcard
    /// (<c>*</c> or <c>?</c> anywhere), never an empty or blank name, never a tool outside <see cref="DelegationTools"/>. An empty
    /// list is refused too: to allow nothing, leave the allowlist out.
    /// </summary>
    public static string? CheckToolAllowlist(IReadOnlyList<string?>? tools)
    {
        if (tools is null) return null;
        if (tools.Count == 0) return "The tool allowlist is empty; leave it out instead.";
        foreach (var tool in tools)
        {
            if (string.IsNullOrWhiteSpace(tool)) return "The tool allowlist holds an empty name.";
            if (tool.IndexOfAny(['*', '?']) >= 0) return "The tool allowlist holds a wildcard (" + tool + "); name each delegation tool explicitly.";
            var bare = BareTool(tool);
            if (!DelegationTools.Contains(bare, StringComparer.Ordinal)) return "The tool allowlist names " + tool + ", which is not a delegation tool (" + string.Join(", ", DelegationTools) + ").";
        }
        return null;
    }

    /// <summary>The command line as it may be logged: the value after the rig pipe option replaced, so the name never reaches a log.</summary>
    public static string[] Redact(IReadOnlyList<string> arguments)
    {
        var copy = arguments.ToArray();
        for (var i = 0; i + 1 < copy.Length; i++) if (copy[i] == "--rig-pipe") copy[i + 1] = "(rig pipe)";
        return copy;
    }
}
#endif
