using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Rig;

namespace Sic.RigDriver;

/// <summary>
/// The isolated live test rig's driver. Makes a scratch folder of its own under <c>--scratch-root</c> (data, workspace and temp
/// inside it, no junction or link anywhere on its way), starts a <c>-p:SicTermTestRig=true</c> build of SicTerm on it with a
/// scrubbed environment and a random pipe name, drives it over that pipe, and writes one JSON result whose status is PASS, FAIL,
/// BLOCKED, QUOTA or TIMEOUT. Whatever happens, SicTerm's whole process tree is ended and the scratch folder removed before it exits.
/// <code>
/// Sic.RigDriver --app &lt;rig SicTerm.exe&gt; --scratch-root &lt;folder&gt; (--self-test | --scenario &lt;file.json&gt;)
///               [--workspace &lt;folder&gt;] [--result &lt;file.json&gt;] [--timeout-sec &lt;n&gt;] [--keep-scratch | --keep-scratch-on-failure]
/// </code>
/// With <c>--workspace</c>, the panes open in that one folder, reused run after run (so an agent asks to trust it once), instead of
/// the run folder's own workspace; data and temp stay the run's own. The folder is the rig's only when it holds
/// <see cref="RigRules.WorkspaceMarker"/>: the driver makes and marks a new or empty folder, refuses one that holds anything else
/// (exit 64), and clears everything in it but the marker before the run and after it (unless the scratch is kept), never the folder
/// itself and never through a junction or link. SicTerm gets it as <c>--rig-workspace</c>, which the rig build checks again.
/// <code>
/// Sic.RigDriver --app &lt;rig SicTerm.exe&gt; --scratch-root &lt;folder&gt; --wsl-teams &lt;distribution&gt; [--wsl-parts &lt;part,...&gt;]
///               [--wsl-parent &lt;folder there&gt;] [--wsl-prompt-sec &lt;n&gt;] [...]
/// </code>
/// runs sub-agents in a WSL distribution instead (WslTeamRun.cs, scripts\Test-WslTeams.ps1), and takes out what it put there.
/// <code>
/// Sic.RigDriver --app &lt;rig SicTerm.exe&gt; --scratch-root &lt;folder&gt; --restarts [--restart-places pc,wsl] [--restart-tools claude,codex]
///               [--claude-model &lt;name&gt;] [--codex-model &lt;name&gt;] [--wsl &lt;distribution&gt;] [--wsl-parent ...] [--wsl-prompt-sec &lt;n&gt;] [...]
/// </code>
/// ends SicTerm and starts it again under real sub-agents, and resumes them (RestartRun.cs, scripts\Test-TeamRestarts.ps1); with
/// <c>--restart-check joined</c> under a real lead too, and looks at whether it has them again (RejoinRun.cs).
/// Exit codes: 0 PASS, 1 FAIL, 2 BLOCKED, 3 QUOTA, 4 TIMEOUT, 64 a command line or scenario that could not be used.
/// <code>
/// Sic.RigDriver --validate-scenario &lt;file.json&gt; [&lt;file.json&gt; ...]
/// </code>
/// checks scenario files only, through the very <see cref="Scenario.Load"/> a run uses, with no SicTerm started and no scratch
/// folder made (scripts\Run-TeamMatrix.ps1 -DryRun): a JSON list of one verdict per file, exit 0 when every file is valid, 64 otherwise.
/// </summary>
internal static class Program
{
    private const string Usage = "Usage: Sic.RigDriver --app <rig SicTerm.exe> --scratch-root <folder> (--self-test | --scenario <file.json> | --wsl-teams <distribution> [--wsl-parts <part,...>] [--wsl-parent <folder>] [--wsl-prompt-sec <n>] | --restarts [--restart-places <pc,wsl>] [--restart-tools <claude,codex>] [--claude-model <name>] [--codex-model <name>] [--wsl <distribution>]) [--workspace <folder>] [--result <file.json>] [--timeout-sec <n>] [--keep-scratch | --keep-scratch-on-failure]\n"
        + "       Sic.RigDriver --validate-scenario <file.json> [<file.json> ...]";

    private static async Task<int> Main(string[] arguments)
    {
        if (arguments.Length > 0 && arguments[0] == "--validate-scenario") return ValidateScenarios(arguments[1..]);
        DriverOptions options;
        Scenario? scenario = null;
        try
        {
            options = DriverOptions.Parse(arguments);
            if (options.ScenarioPath is { } path) scenario = Scenario.Load(path);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Sic.RigDriver: " + exception.Message);
            Console.Error.WriteLine(Usage);
            return 64;
        }
        var run = new RigRun(options, scenario);
        var result = await run.ExecuteAsync();
        var text = result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        if (options.ResultPath is { } resultPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
            File.WriteAllText(resultPath, text);
        }
        Console.WriteLine(text);
        return ExitCode(RigRun.Str(result, "status"));
    }

    internal static int ExitCode(string? status) => status switch
    {
        RigRules.Pass => 0, RigRules.Blocked => 2, RigRules.Quota => 3, RigRules.Timeout => 4, _ => 1
    };

    /// <summary>Each file through <see cref="Scenario.Load"/>, as a run would load it: 0 when every one loads, 64 otherwise.</summary>
    private static int ValidateScenarios(string[] files)
    {
        if (files.Length == 0 || files.Any(file => file.StartsWith("--", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("Sic.RigDriver: --validate-scenario takes one or more scenario files and nothing else.");
            Console.Error.WriteLine(Usage);
            return 64;
        }
        var verdicts = new JsonArray();
        var allValid = true;
        foreach (var file in files)
        {
            // The path as given until it is made full, so a file that is not a path at all (empty, blank, a bad character) is a
            // failed verdict of its own rather than the end of the whole batch.
            var path = file;
            try
            {
                path = Path.GetFullPath(file);
                var loaded = Scenario.Load(path);
                verdicts.Add(new JsonObject
                {
                    ["file"] = path, ["valid"] = true, ["name"] = loaded.Name, ["steps"] = loaded.Steps.Count,
                    ["ops"] = new JsonArray([.. loaded.Steps.Select(step => (JsonNode?)JsonValue.Create(RigRun.Str(step, "op")))]),
                    ["timeout_sec"] = loaded.TimeoutSeconds,
                    ["tool_allowlist"] = loaded.ToolAllowlist is { } tools ? new JsonArray([.. tools.Select(tool => (JsonNode?)JsonValue.Create(tool))]) : null
                });
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                allValid = false;
                verdicts.Add(new JsonObject { ["file"] = path, ["given"] = file, ["valid"] = false, ["error"] = exception.Message });
            }
        }
        Console.WriteLine(verdicts.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return allValid ? 0 : 64;
    }
}

internal sealed record DriverOptions(string App, string ScratchRoot, bool SelfTest, string? ScenarioPath, string? ResultPath, int TimeoutSeconds, bool KeepScratch, bool KeepScratchOnFailure = false, string? Workspace = null, WslTeamOptions? Wsl = null, RestartOptions? Restarts = null)
{
    public static DriverOptions Parse(string[] arguments)
    {
        string? app = null, scratch = null, scenario = null, result = null, workspace = null, distribution = null, parts = null, parent = null, restartsIn = null, places = null, tools = null, claudeModel = null, codexModel = null, check = null;
        bool selfTest = false, restart = false;
        bool keep = false, keepOnFailure = false;
        int? timeout = null, prompt = null;
        for (var i = 0; i < arguments.Length; i++)
        {
            string Next() => i + 1 < arguments.Length ? arguments[++i] : throw new ArgumentException(arguments[i] + " needs a value.");
            switch (arguments[i])
            {
                case "--app": app = Path.GetFullPath(Next()); break;
                case "--scratch-root": scratch = Path.GetFullPath(Next()); break;
                case "--self-test": selfTest = true; break;
                case "--scenario": scenario = Path.GetFullPath(Next()); break;
                case "--workspace": workspace = Next(); break;
                case "--result": result = Path.GetFullPath(Next()); break;
                case "--timeout-sec": timeout = int.TryParse(Next(), out var seconds) && seconds is >= 10 and <= 7200 ? seconds : throw new ArgumentException("--timeout-sec is 10 to 7200."); break;
                case "--wsl-teams": distribution = Next(); break;
                case "--wsl-parts": parts = Next(); break;
                case "--restarts": restart = true; break;
                case "--restart-places": places = Next(); break;
                case "--restart-tools": tools = Next(); break;
                case "--restart-check": check = Next(); break;
                case "--claude-model": claudeModel = Next(); break;
                case "--codex-model": codexModel = Next(); break;
                case "--wsl": restartsIn = Next(); break;
                case "--wsl-parent": parent = Next(); break;
                case "--wsl-prompt-sec": prompt = int.TryParse(Next(), out var held) && held is >= 0 and <= 600 ? held : throw new ArgumentException("--wsl-prompt-sec is 0 to 600."); break;
                case "--keep-scratch": keep = true; break;
                case "--keep-scratch-on-failure": keepOnFailure = true; break;
                default: throw new ArgumentException("Unknown option: " + arguments[i]);
            }
        }
        if (app is null || !File.Exists(app)) throw new ArgumentException("--app must name the rig build's SicTerm.exe.");
        if (scratch is null) throw new ArgumentException("--scratch-root is required.");
        if (!restart && (restartsIn ?? places ?? tools ?? claudeModel ?? codexModel ?? check) is not null) throw new ArgumentException("--wsl, --restart-check, --restart-places, --restart-tools, --claude-model and --codex-model go with --restarts.");
        var restarts = restart ? new RestartOptions(RestartRules.Read("--restart-places", places, RestartRules.AllPlaces), RestartRules.Read("--restart-tools", tools, RestartRules.AllTools), claudeModel, codexModel, prompt ?? 60, check == RestartRules.Joined) : null;
        if (check is not (null or RestartRules.LimitsCheck or RestartRules.Joined)) throw new ArgumentException("--restart-check is limits or joined.");
        if (restarts is { Joined: true, Tools.Count: not 1 }) throw new ArgumentException("--restart-check joined needs one tool, which the lead is too.");
        if (restarts is { Joined: true } && restarts.ModelOf(restarts.Tools[0]) is null) throw new ArgumentException("--restart-check joined needs the tool's model.");
        if (new[] { selfTest, scenario is not null, distribution is not null, restart }.Count(given => given) != 1) throw new ArgumentException("Give --self-test, --scenario <file>, --wsl-teams <distribution> or --restarts, one of them.");
        if (restarts?.Places.Contains(RestartRules.Wsl) == true) distribution = restartsIn ?? throw new ArgumentException("--restarts in wsl needs --wsl <distribution>.");
        if (restart && parts is not null) throw new ArgumentException("--wsl-parts goes with --wsl-teams.");
        if (distribution is null && (parts ?? parent) is not null || distribution is null && !restart && prompt is not null) throw new ArgumentException("--wsl-parts, --wsl-parent and --wsl-prompt-sec go with --wsl-teams, the last two with --restarts too, --wsl-parent in wsl alone.");
        if (distribution is not null && !WslTeamRules.IsDistribution(distribution)) throw new ArgumentException("--wsl-teams is a WSL distribution's name.");
        if (parent is not null && !WslTeamRules.IsParent(parent)) throw new ArgumentException("--wsl-parent is a full path in the distribution, without . or .. in it.");
        var wsl = distribution is null ? null : new WslTeamOptions(distribution, WslTeamRules.ReadParts(parts), parent, prompt ?? 60);
        if (keep && keepOnFailure) throw new ArgumentException("Give --keep-scratch or --keep-scratch-on-failure, not both.");
        if (workspace is not null) workspace = CheckWorkspace(workspace, scratch, app, scenario, result);
        return new DriverOptions(app, scratch, selfTest, scenario, result, timeout ?? (selfTest ? 180 : 900), keep, keepOnFailure, workspace, wsl, restarts);
    }

    /// <summary>
    /// <c>--workspace</c>, resolved, once <see cref="RigDriverRules.CheckWorkspace"/> allows it: apart from the scratch root, the app's
    /// folder and this repository, and the rig's own or new or empty. The scenario and the result never lie in it, which is cleared.
    /// </summary>
    private static string CheckWorkspace(string given, string scratch, string app, string? scenario, string? result)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(localAppData) || string.IsNullOrEmpty(userProfile)) throw new ArgumentException("--workspace needs LOCALAPPDATA and USERPROFILE, so SicTerm's own folders can be kept out of it.");
        if (RigDriverRules.CheckWorkspace(given, scratch, app, FindRepository(), localAppData, userProfile,
                [Path.GetTempPath(), Environment.GetEnvironmentVariable("TEMP"), Environment.GetEnvironmentVariable("TMP")], out var workspace) is { } refused)
            throw new ArgumentException("--workspace refused: " + refused);
        // Each file itself and its folder, resolved: a link at either, or a spelling that does not resolve safely, is refused.
        foreach (var (name, file) in new[] { ("--scenario", scenario), ("--result", result) })
            if (RigDriverRules.CheckRunFile(workspace, name, file) is { } fileRefused) throw new ArgumentException(fileRefused);
        return workspace;
    }

    /// <summary>The repository the driver was built in: the nearest folder above it that holds SuperIntelligentChat.slnx; null when none does.</summary>
    private static string? FindRepository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "SuperIntelligentChat.slnx"))) return folder.FullName;
        return null;
    }
}

/// <summary>
/// A live matrix scenario: optional <c>teams</c> (configure_teams' parameters), an optional <c>tool_allowlist</c> of delegation
/// tools named one by one (never a wildcard; it must name search, show and limits, which the rig cannot refuse, or the scenario
/// is refused as unsupported), sent with every configure_teams and checked enforced before the steps run; an optional
/// <c>timeout_sec</c>, which can shorten the run's wall clock but never lengthen it; and <c>steps</c>, each an object with
/// an <c>op</c>: open_pane, configure_teams, send_input, wait_screen, wait_panes, wait_comms, read_screen, close_pane or sleep.
/// Checked whole before SicTerm starts, so a scenario that cannot run costs nothing.
/// </summary>
internal sealed record Scenario(string Name, JsonObject? Teams, IReadOnlyList<string>? ToolAllowlist, int? TimeoutSeconds, IReadOnlyList<JsonObject> Steps)
{
    public static readonly IReadOnlyList<string> Ops = ["open_pane", "configure_teams", "send_input", "wait_screen", "wait_panes", "wait_comms", "read_screen", "close_pane", "sleep"];

    public static Scenario Load(string path)
    {
        var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new ArgumentException("The scenario is not a JSON object.");
        var name = RigRun.Str(root, "name") ?? Path.GetFileNameWithoutExtension(path);
        var teams = root["teams"] switch { null => null, JsonObject value => value, _ => throw new ArgumentException("teams is an object of configure_teams' parameters.") };
        List<string>? tools = null;
        if (root["tool_allowlist"] is { } listed)
        {
            if (listed is not JsonArray array) throw new ArgumentException("tool_allowlist is a list of tool names.");
            var names = array.Select(item => item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null).ToList();
            if (RigRules.CheckEnforceableAllowlist(names) is { } refused) throw new ArgumentException(refused);
            tools = names.Select(item => item!).ToList();
        }
        int? timeout = root["timeout_sec"] is JsonValue t && t.TryGetValue<int>(out var seconds) ? seconds is >= 10 and <= 7200 ? seconds : throw new ArgumentException("timeout_sec is 10 to 7200.") : null;
        if (root["steps"] is not JsonArray steps || steps.Count == 0) throw new ArgumentException("steps is a non-empty list.");
        var checkedSteps = new List<JsonObject>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step) throw new ArgumentException($"Step {i + 1} is not an object.");
            var op = RigRun.Str(step, "op");
            if (op is null || !Ops.Contains(op)) throw new ArgumentException($"Step {i + 1} has no known op ({string.Join(", ", Ops)}).");
            if (op == "open_pane")
            {
                var alias = RigRun.Str(step, "as") ?? throw new ArgumentException($"Step {i + 1}: open_pane needs as, the name later steps use.");
                if (!named.Add(alias)) throw new ArgumentException($"Step {i + 1}: the name {alias} is taken.");
                if (RigRun.Str(step, "agent") is null) throw new ArgumentException($"Step {i + 1}: open_pane needs agent.");
                var folder = RigRun.Str(step, "folder") ?? ".";
                if (Path.IsPathRooted(folder) || folder.Split('/', '\\').Contains("..")) throw new ArgumentException($"Step {i + 1}: folder is a path inside the workspace, without .. or a root.");
            }
            if (op is "send_input" or "wait_screen" or "read_screen" or "close_pane" && RigRun.Str(step, "pane") is not { } pane)
                throw new ArgumentException($"Step {i + 1}: {op} needs pane, a name an earlier open_pane gave.");
            if (op is "send_input" or "wait_screen" or "read_screen" or "close_pane" && !named.Contains(RigRun.Str(step, "pane")!))
                throw new ArgumentException($"Step {i + 1}: no earlier open_pane is named {RigRun.Str(step, "pane")}.");
            if (op is "wait_panes" or "wait_comms" && RigRun.Str(step, "lead") is { } lead && !named.Contains(lead))
                throw new ArgumentException($"Step {i + 1}: no earlier open_pane is named {lead}.");
            if (op == "configure_teams" && step.ContainsKey("tool_allowlist")) throw new ArgumentException($"Step {i + 1}: give tool_allowlist once, at the top of the scenario; every configure_teams carries it.");
            if (teams?.ContainsKey("tool_allowlist") == true) throw new ArgumentException("Give tool_allowlist at the top of the scenario, not inside teams.");
            if (op == "wait_screen" && RigRun.Str(step, "contains") is null) throw new ArgumentException($"Step {i + 1}: wait_screen needs contains.");
            if (op == "send_input" && RigDriverRules.CheckUntilWorking(step) is { } untilRefused) throw new ArgumentException($"Step {i + 1}: {untilRefused}");
            if (op == "sleep" && !(step["seconds"] is JsonValue s && s.TryGetValue<double>(out var wait) && wait is > 0 and <= 120)) throw new ArgumentException($"Step {i + 1}: sleep needs seconds, up to 120.");
            checkedSteps.Add(step);
        }
        return new Scenario(name, teams, tools, timeout, checkedSteps);
    }
}

/// <summary>One run: the scratch folder, SicTerm, the calls, the result, and the teardown, which always happens.</summary>
internal sealed partial class RigRun(DriverOptions options, Scenario? scenario)
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30), OpenTimeout = TimeSpan.FromSeconds(120), Poll = TimeSpan.FromMilliseconds(250);

    private readonly JsonArray _steps = [];
    private readonly JsonObject _captures = [];
    private readonly Dictionary<string, string> _panes = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = new();
    private string _status = RigRules.Pass;
    private string? _reason;
    private long _commsSeen;
    /// <summary>The newest Team Comms line a wait_comms step has counted: later steps count only lines after it.</summary>
    private long _commsConsumed;

    /// <summary>A run that ends early with a status of its own: BLOCKED, QUOTA or TIMEOUT.</summary>
    private sealed class RunStop(string status, string reason) : Exception(reason) { public string Status { get; } = status; }

    public async Task<JsonObject> ExecuteAsync()
    {
        _clock.Start();
        var started = DateTimeOffset.UtcNow;
        // A scenario may shorten the command line's wall clock, never lengthen it.
        var timeoutSeconds = Math.Min(options.TimeoutSeconds, scenario?.TimeoutSeconds ?? options.TimeoutSeconds);
        using var wallClock = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        string? runFolder = null;
        RigProcess? process = null;
        RigClient? client = null;
        JsonObject exit = new() { ["exited"] = false };
        var scratchRemoved = false;
        // The lease on the shared workspace, held from its preparation through the teardown: a folder refused as not the rig's, or
        // held by another run, is never touched, and two runs never share one at once.
        RigWorkspace? lease = null;
        bool? workspaceCleared = null;
        string? workspaceRetained = null, workspaceRetentionError = null;
        ulong? runFolderId = null;
        var workspace = options.Workspace;
        // One run at a time in a distribution: a later one takes an earlier one's folder for a killed run's.
        using var alone = options.Wsl is null ? null : new Semaphore(1, 1, @"Local\sicterm-team-check");
        var first = alone?.WaitOne(0) != false;
        try
        {
            if (!first) throw new InvalidOperationException("Another --wsl-teams run is under way.");
            if (options.Workspace is { } shared) lease = Step("workspace", () => RigDriverRules.PrepareWorkspace(shared));
            // Its file id is read from the handle that made it: teardown removes this folder and no other, even if something is put in its place.
            runFolder = Step("scratch", () =>
            {
                var made = RigDriverRules.CreateScratch(options.ScratchRoot, options.Workspace is null, out var id);
                runFolderId = id;
                return made;
            });
            if (options.ResultPath is { } resultPath && RigRules.IsInside(runFolder, resultPath)) throw new ArgumentException("--result must lie outside the run's scratch folder, which is removed.");
            var data = Path.Combine(runFolder, "data");
            workspace ??= Path.Combine(runFolder, "workspace");
            var temp = Path.Combine(runFolder, "temp");
            var pipe = RigRules.NewPipeName();
            string[] launch = options.Workspace is { } dedicated ? ["--data-dir", data, "--rig-pipe", pipe, "--rig-workspace", dedicated] : ["--data-dir", data, "--rig-pipe", pipe];
            _tree = () => process?.Ids() ?? [];
            _restart = async (hard, between) =>
            {
                if (hard) Step("end_hard", () => { process!.Kill(); return true; });
                else await StepAsync("quit", () => client!.CallAsync("quit", null, CallTimeout, wallClock.Token));
                var ended = await StepAsync("exit", async () => await process!.WaitForExitAsync(TimeSpan.FromSeconds(60), wallClock.Token) ?? throw new RunStop(RigRules.Timeout, "SicTerm did not exit within 60 seconds."));
                if (!hard && ended != 0) throw new InvalidOperationException("SicTerm exited with code " + ended + ".");
                await client!.DisposeAsync();
                client = null;
                // What SicTerm had started goes by itself in this time, also when nobody asked it to, or a resume could meet it.
                await StepAsync("tree_ended", async () =>
                {
                    if (await process!.WaitForTreeAsync(TimeSpan.FromSeconds(15), wallClock.Token) is 0) return true;
                    var names = process.LeftNames();
                    return names.Count > 0 && names.All(WslTeamRules.IsWindowsOwn) ? true : throw new InvalidOperationException("Still running 15 seconds after SicTerm had ended: " + string.Join(", ", names) + ".");
                });
                process!.KillTree();
                process.Dispose();
                process = null;
                between(data);
                var next = RigRules.NewPipeName();
                launch[3] = next;
                process = Step("launch_again", () => RigProcess.Start(options.App, launch, RigDriverRules.ScrubbedEnvironment(Environment.GetEnvironmentVariables(), temp), Path.GetDirectoryName(options.App)!));
                client = await StepAsync("connect", () => RigClient.ConnectAsync(next, process, TimeSpan.FromSeconds(60), wallClock.Token));
                await StepAsync("ping", () => WaitReadyAsync(client, process, data, runFolder, wallClock.Token));
                return client;
            };
            process = Step("launch", () => RigProcess.Start(options.App, launch, RigDriverRules.ScrubbedEnvironment(Environment.GetEnvironmentVariables(), temp), Path.GetDirectoryName(options.App)!));
            client = await StepAsync("connect", () => RigClient.ConnectAsync(pipe, process, TimeSpan.FromSeconds(60), wallClock.Token));
            var ping = await StepAsync("ping", () => WaitReadyAsync(client, process, data, runFolder, wallClock.Token));
            // The rig build holds the very workspace the driver prepared, as its own check resolved it.
            if (options.Workspace is { } held && !string.Equals(Str(ping, "workspace"), held, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The rig holds another workspace than the driver's: " + (Str(ping, "workspace") ?? "none"));
            if (options.SelfTest) await SelfTestAsync(client, workspace, wallClock.Token);
            else if (options.Restarts is not null) await RestartsAsync(client, workspace, wallClock.Token);
            else if (options.Wsl is not null) await WslTeamsAsync(client, workspace, wallClock.Token);
            else await ScenarioAsync(client, scenario!, workspace, wallClock.Token);
            await StepAsync("quit", () => client!.CallAsync("quit", null, CallTimeout, wallClock.Token));
            // Within the run's wall clock too: the wait ends when either runs out.
            var code = await process.WaitForExitAsync(TimeSpan.FromSeconds(60), wallClock.Token);
            if (code is null) throw new RunStop(RigRules.Timeout, "SicTerm did not exit within 60 seconds of quit.");
            if (code != 0) throw new InvalidOperationException("SicTerm exited with code " + code + ".");
            Record("clean_exit", true, 0, "exit code 0");
        }
        catch (RunStop stop) { Fail(stop.Status, stop.Message); }
        catch (OperationCanceledException) when (wallClock.IsCancellationRequested) { Fail(RigRules.Timeout, "The run passed its wall-clock limit of " + timeoutSeconds + " seconds."); }
        catch (TimeoutException exception) { Fail(RigRules.Timeout, exception.Message); }
        catch (RigCallException exception) { Fail(RigRules.Fail, exception.Message); }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException
            or JsonException or System.ComponentModel.Win32Exception or InvalidDataException)
        {
            Fail(RigRules.Fail, exception.Message);
        }
        finally
        {
            if (_status != RigRules.Pass && client is not null && process is { Running: true }) await CaptureScreensAsync(client);
            if (client is not null) await client.DisposeAsync();
            if (process is not null)
            {
                // What is left of the tree after SicTerm's own exit (its browser, consoles, agents) gets a moment to go by itself: on a
                // pass up to 15 seconds within what is left of the run's wall clock; on any other end, 2 seconds of cleanup before the kill.
                var left = _status == RigRules.Pass
                    ? await process.WaitForTreeAsync(TimeSpan.FromSeconds(15), wallClock.Token)
                    : await process.WaitForTreeAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
                if (_status == RigRules.Pass && wallClock.IsCancellationRequested) Fail(RigRules.Timeout, "The run passed its wall-clock limit of " + timeoutSeconds + " seconds before SicTerm's tree had ended.");
                // SicTerm's own exit, read now whether it ended on quit, by itself or not at all (null while it still runs).
                exit = new JsonObject { ["exited"] = !process.Running, ["code"] = process.ExitCode, ["leftover_processes"] = left is { } count ? count : "unknown" };
                var names = left > 0 ? process.LeftNames() : [];
                if (names.Count > 0) exit["leftover_names"] = new JsonArray([.. names.Select(name => (JsonNode?)JsonValue.Create(name))]);
                // Windows' own part of a WSL session is not SicTerm's to wait for; it is named in the result.
                if (options.Wsl is not null && names.Count > 0 && names.All(WslTeamRules.IsWindowsOwn)) left = 0;
                process.KillTree();
                process.Dispose();
                if (left is null && _status == RigRules.Pass) Fail(RigRules.Fail, "The job could not say whether SicTerm's tree had ended; whatever was left was ended.");
                if (left > 0 && _status == RigRules.Pass) Fail(RigRules.Fail, left + " process(es) of SicTerm's tree were still running after it exited; they were ended.");
            }
            if (options.Restarts is not null) await RemoveTranscriptsAsync();
            if (options.Wsl is not null) await WslSweepAsync();
            if (first) alone?.Release();
            // The scratch folder stays for a look only when asked: always (--keep-scratch) or after a run that did not pass
            // (--keep-scratch-on-failure). Under --keep-scratch-on-failure a run that passed can still fail in teardown (a workspace
            // or scratch folder that cannot be cleared or removed), so its workspace files are staged into the run folder before the
            // workspace is cleared, and the staged copy is removed last, with the run folder, only once everything else went.
            var keepScratch = RigDriverRules.KeepsScratch(options.KeepScratch, options.KeepScratchOnFailure, _status);
            string? staged = null;
            if (lease is not null)
            {
                try
                {
                    // Copied before the lease goes, so the next run, which clears the workspace first, never takes them. When they
                    // cannot be kept (the run folder missing included), the error is recorded whatever the status already was, and
                    // the workspace is given up (its marker removed): no later run clears it until someone has looked.
                    var stage = !keepScratch && options.KeepScratchOnFailure;
                    if (keepScratch || stage)
                    {
                        try
                        {
                            if (lease.HoldsEntries())
                            {
                                if (runFolder is null || !Directory.Exists(runFolder))
                                    throw new IOException("the run folder (" + (runFolder ?? "never made") + ") is missing or cannot be reached, so the workspace's files have nowhere to go.");
                                var retained = Path.Combine(runFolder, RetainedName);
                                lease.RetainInto(retained);
                                workspaceRetained = retained;
                                if (stage) staged = retained;
                            }
                        }
                        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
                        {
                            workspaceRetentionError = exception.Message;
                            Fail(RigRules.Fail, "The shared workspace could not be kept in the run folder: " + exception.Message);
                            try { lease.Abandon(); workspaceRetentionError += " The workspace's marker was removed, so no later run clears it; look at it, then empty it by hand."; }
                            catch (Exception abandon) when (abandon is IOException or UnauthorizedAccessException)
                            {
                                workspaceRetentionError += " Its marker could not be removed either (" + abandon.Message + "): stop the matrix before another run clears it.";
                            }
                        }
                    }
                    if (!keepScratch && workspaceRetentionError is null)
                    {
                        // The shared workspace is emptied but for its marker, never removed, on the same terms as the scratch folder.
                        var problem = await ClearWorkspaceAsync(lease);
                        workspaceCleared = problem is null;
                        if (problem is not null) Fail(RigRules.Fail, "The shared workspace could not be cleared: " + problem);
                    }
                }
                finally { lease.Dispose(); }
            }
            // Decided again: a copy or clear that failed turns a pass into a failure, which --keep-scratch-on-failure keeps.
            keepScratch = RigDriverRules.KeepsScratch(options.KeepScratch, options.KeepScratchOnFailure, _status);
            if (runFolder is not null && !keepScratch)
            {
                // Through handles, bound to the folder the run made (its file id): everything but the staged copy first; then, once
                // the run folder itself is open for deletion, the copy and the folder.
                var removal = (Done: false, KeptTouched: false, Problem: (string?)"its file id was never taken");
                if (runFolderId is { } id)
                {
                    removal = staged is null ? (true, false, null) : await RigDriverRules.RemoveRunFolderAsync(runFolder, id, RetainedName, removeKept: false);
                    if (removal.Done) removal = await RigDriverRules.RemoveRunFolderAsync(runFolder, id, staged is null ? null : RetainedName, removeKept: true);
                }
                scratchRemoved = removal.Done;
                if (!scratchRemoved)
                {
                    Fail(RigRules.Fail, "The scratch folder could not be removed: " + runFolder + (removal.Problem is { } why ? " (" + why + ")" : ""));
                    // The staged copy is whole until its own removal began, and is kept with the run folder; once begun, what is left of
                    // it is said to be incomplete, never offered as the workspace's files.
                    if (staged is not null && removal.KeptTouched)
                    {
                        workspaceRetained = null;
                        workspaceRetentionError = "The scratch folder's removal stopped partway through the staged copy of the workspace (" + staged
                            + "); what is left of it is incomplete, and the workspace was already cleared.";
                    }
                }
                else if (staged is not null) workspaceRetained = null;   // passed: the staged copy went with the run folder
            }
        }
        return new JsonObject
        {
            ["status"] = _status,
            ["reason"] = _reason,
            ["mode"] = options.SelfTest ? "self-test" : options.Restarts is not null ? "restarts" : options.Wsl is not null ? "wsl-teams" : "scenario",
            ["wsl"] = options.Wsl is not null && options.Restarts is null ? WslResult() : null,
            ["restarts"] = options.Restarts is not null ? RestartResult() : null,
            ["scenario"] = scenario?.Name,
            ["tool_allowlist"] = scenario?.ToolAllowlist is { } tools ? new JsonArray([.. tools.Select(tool => (JsonNode?)JsonValue.Create(tool))]) : null,
            ["started_at"] = started.ToString("O"),
            ["elapsed_ms"] = _clock.ElapsedMilliseconds,
            ["app"] = options.App,
            ["scratch"] = runFolder,
            ["scratch_removed"] = scratchRemoved,
            ["workspace"] = runFolder is null && options.Workspace is null ? null : workspace,
            ["workspace_shared"] = options.Workspace is not null,
            ["workspace_cleared"] = workspaceCleared,
            ["workspace_retained"] = workspaceRetained,
            ["workspace_retention_error"] = workspaceRetentionError,
            ["exit"] = exit,
            ["steps"] = _steps,
            ["captures"] = _captures
        };
    }

    // ---- the scratch folder and the environment ----

    /// <summary>The folder in a kept run folder that a failed run's workspace files are copied into.</summary>
    private const string RetainedName = "workspace-retained";

    /// <summary>
    /// <see cref="RigWorkspace.Clear"/>, tried again for up to 10 seconds while a file is still held (an agent's process tree has
    /// only just been ended); never again once it refuses outright (a junction or link, an ambiguous name). Null once cleared.
    /// </summary>
    private static async Task<string?> ClearWorkspaceAsync(RigWorkspace lease)
    {
        string? problem = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            try { lease.Clear(); return null; }
            catch (InvalidOperationException refused) { return refused.Message; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { problem = exception.Message; await Task.Delay(250); }
        }
        return problem;
    }

    // ---- the self-test ----

    /// <summary>
    /// The zero-cost round trip: a shell pane in the workspace with no profile, listed, typed into, read back, closed. The line typed
    /// prints RIG_OK without holding it whole, so the screen shows it only once the shell has run the line.
    /// </summary>
    private async Task SelfTestAsync(RigClient client, string workspace, CancellationToken stop)
    {
        // The tool allowlist, through the rig's own gate and with teams left off: enforced when set, refused as unsupported when it
        // leaves out a tool the rig cannot refuse, and gone once a later configure_teams leaves it out.
        await StepAsync("tool_allowlist", async () =>
        {
            var tools = new[] { "ls", "mcp__sicterm__wait", "search", "show", "limits" };
            var held = await client.CallAsync("configure_teams", new JsonObject { ["allow_agent_teams"] = false, ["tool_allowlist"] = new JsonArray([.. tools.Select(tool => (JsonNode?)JsonValue.Create(tool))]) }, CallTimeout, stop);
            if (held?["tool_allowlist"]?.ToJsonString() != "[\"limits\",\"ls\",\"search\",\"show\",\"wait\"]") throw new InvalidOperationException("configure_teams did not hold the allowlist: " + held?.ToJsonString());
            var proof = await ProveAllowlistAsync(client, tools, stop);
            try
            {
                await client.CallAsync("configure_teams", new JsonObject { ["allow_agent_teams"] = false, ["tool_allowlist"] = new JsonArray("spawn") }, CallTimeout, stop);
                throw new InvalidOperationException("An allowlist without search, show and limits was accepted.");
            }
            catch (RigCallException refused) when (refused.Code == "unsupported") { }
            try
            {
                await client.CallAsync("configure_teams", new JsonObject { ["allow_agent_teams"] = false, ["tool_allowlist"] = new JsonArray("*") }, CallTimeout, stop);
                throw new InvalidOperationException("A wildcard allowlist was accepted.");
            }
            catch (RigCallException refused) when (refused.Code == "bad_request") { }
            var cleared = await client.CallAsync("configure_teams", new JsonObject { ["allow_agent_teams"] = false }, CallTimeout, stop);
            var spawn = await client.CallAsync("probe_tool", new JsonObject { ["method"] = "spawn" }, CallTimeout, stop);
            if (cleared?["tool_allowlist"] is not null || spawn?["allowed"]?.GetValueKind() != JsonValueKind.True)
                throw new InvalidOperationException("A configure_teams without an allowlist kept the earlier one.");
            return proof;
        });

        var opened = await StepAsync("open_pane", () => client.CallAsync("open_pane", new JsonObject
        {
            ["agent"] = "shell", ["folder"] = workspace, ["extra_args"] = new JsonArray("-NoLogo", "-NoProfile")
        }, OpenTimeout, stop));
        var pane = Str(opened, "pane_id") ?? throw new InvalidOperationException("open_pane returned no pane_id.");
        await StepAsync("list_panes", async () =>
        {
            await WaitForAsync("the shell pane to be listed running", TimeSpan.FromSeconds(20), async due =>
                (await client.CallAsync("list_panes", null, CallTimeout, due) as JsonArray)?.OfType<JsonObject>().Any(item => Str(item, "pane_id") == pane && item["is_running"]?.GetValue<bool>() == true) == true, stop);
            return true;
        });
        await StepAsync("prompt", async () => { await WaitForScreenAsync(client, pane, "PS ", TimeSpan.FromSeconds(30), stop); return true; });
        await StepAsync("send_input", () => client.CallAsync("send_input", new JsonObject { ["pane_id"] = pane, ["text"] = "echo ('RIG' + '_OK')", ["enter"] = true }, CallTimeout, stop));
        await StepAsync("read_screen", async () => { await WaitForScreenAsync(client, pane, "RIG_OK", TimeSpan.FromSeconds(30), stop); return true; });
        var closed = await StepAsync("close_pane", () => client.CallAsync("close_pane", new JsonObject { ["pane_id"] = pane }, OpenTimeout, stop));
        if (closed?["closed"]?.GetValue<bool>() != true) throw new InvalidOperationException("close_pane left the pane open.");
        var after = await client.CallAsync("list_panes", null, CallTimeout, stop) as JsonArray;
        if (after?.OfType<JsonObject>().Any(item => Str(item, "pane_id") == pane) == true) throw new InvalidOperationException("The closed pane is still listed.");
    }

    // ---- scenarios ----

    private async Task ScenarioAsync(RigClient client, Scenario run, string workspace, CancellationToken stop)
    {
        // Sent once at the start whenever the scenario has teams or an allowlist, and again by every configure_teams step, always
        // with the scenario's allowlist, which the rig answers back and which is then proven enforced before any step runs.
        if (run.Teams is not null || run.ToolAllowlist is not null)
            await StepAsync("configure_teams", () => ConfigureAsync(client, run, run.Teams, stop));
        if (run.ToolAllowlist is not null) await StepAsync("tool_allowlist_enforced", () => ProveAllowlistAsync(client, run.ToolAllowlist, stop));
        var index = 0;
        foreach (var step in run.Steps)
        {
            index++;
            var op = Str(step, "op")!;
            var who = Str(step, "as") ?? Str(step, "pane");
            var label = $"{index}:{op}" + (who is null ? "" : ":" + who);
            double Seconds(double fallback) => step["timeout_sec"] is JsonValue value && value.TryGetValue<double>(out var asked) ? Math.Clamp(asked, 1, 7200) : fallback;
            switch (op)
            {
                case "configure_teams":
                {
                    var parameters = (JsonObject)step.DeepClone();
                    parameters.Remove("op");
                    parameters.Remove("allow_blocked");
                    await StepAsync(label, () => ConfigureAsync(client, run, parameters, stop));
                    break;
                }
                case "open_pane":
                {
                    var folder = Path.GetFullPath(Path.Combine(workspace, Str(step, "folder") ?? "."));
                    if (!RigRules.IsInside(workspace, folder)) throw new ArgumentException(label + ": the folder leaves the workspace.");
                    // Checked before it is made and again after, so a junction planted in the workspace is never followed.
                    if (RigRules.FindReparsePoint(folder) is { } before) throw new InvalidOperationException(label + ": a junction or link lies at or above the folder: " + before);
                    Directory.CreateDirectory(folder);
                    if (RigRules.FindReparsePoint(folder) is { } after) throw new InvalidOperationException(label + ": a junction or link lies at or above the folder: " + after);
                    var parameters = new JsonObject { ["agent"] = Str(step, "agent"), ["folder"] = folder, ["direct"] = step["direct"]?.DeepClone() ?? false };
                    if (step["prompt"] is { } prompt) parameters["prompt"] = prompt.DeepClone();
                    if (step["extra_args"] is { } extra) parameters["extra_args"] = extra.DeepClone();
                    var opened = await StepAsync(label, () => client.CallAsync("open_pane", parameters, OpenTimeout, stop));
                    _panes[Str(step, "as")!] = Str(opened, "pane_id") ?? throw new InvalidOperationException(label + ": open_pane returned no pane_id.");
                    break;
                }
                case "send_input":
                    await StepAsync(label, () => client.CallAsync("send_input", new JsonObject
                    {
                        ["pane_id"] = PaneOf(step), ["text"] = Str(step, "text") ?? "", ["enter"] = step["enter"]?.DeepClone() ?? false,
                        ["until_working"] = step["until_working"]?.DeepClone() ?? false
                    }, CallTimeout, stop));
                    break;
                case "wait_screen":
                    await StepAsync(label, async () => { await WaitForScreenAsync(client, PaneOf(step), Str(step, "contains")!, TimeSpan.FromSeconds(Seconds(120)), stop, due => WatchCommsAsync(client, step, due)); return true; });
                    break;
                case "wait_panes":
                {
                    var lead = Str(step, "lead") is { } name ? _panes[name] : null;
                    var atLeast = step["children_at_least"] is JsonValue n && n.TryGetValue<int>(out var count) ? count : 1;
                    await StepAsync(label, async () =>
                    {
                        await WaitForAsync($"{atLeast} sub-agent pane(s)", TimeSpan.FromSeconds(Seconds(300)), async due =>
                        {
                            await WatchCommsAsync(client, step, due);
                            var panes = await client.CallAsync("list_panes", null, CallTimeout, due) as JsonArray;
                            return panes?.OfType<JsonObject>().Count(item => Str(item, "lead_id") is { } of && (lead is null || of == lead)) >= atLeast;
                        }, stop);
                        return true;
                    });
                    break;
                }
                case "wait_comms":
                {
                    var kind = Str(step, "kind") ?? "Reply";
                    var lead = Str(step, "lead") is { } name ? _panes[name] : null;
                    var contains = Str(step, "contains");
                    var atLeast = step["count_at_least"] is JsonValue n && n.TryGetValue<int>(out var count) ? count : 1;
                    await StepAsync(label, async () =>
                    {
                        await WaitForAsync($"{atLeast} new Team Comms {kind} line(s)", TimeSpan.FromSeconds(Seconds(600)), async due =>
                        {
                            await WatchCommsAsync(client, step, due);
                            // Only lines after the last one an earlier wait_comms counted, so a reply already counted never counts again.
                            var comms = await client.CallAsync("read_comms", new JsonObject { ["lead_id"] = lead, ["since_id"] = _commsConsumed, ["limit"] = 300 }, CallTimeout, due);
                            if (RigDriverRules.MatchComms(comms?["entries"] as JsonArray, _commsConsumed, kind, contains, atLeast) is not { } counted) return false;
                            _commsConsumed = counted;
                            return true;
                        }, stop);
                        return true;
                    });
                    break;
                }
                case "read_screen":
                {
                    var screen = await StepAsync(label, () => client.CallAsync("read_screen", new JsonObject { ["pane_id"] = PaneOf(step) }, CallTimeout, stop));
                    _captures[label] = Str(screen, "text");
                    break;
                }
                case "close_pane":
                {
                    var closed = await StepAsync(label, () => client.CallAsync("close_pane", new JsonObject { ["pane_id"] = PaneOf(step) }, OpenTimeout, stop));
                    if (closed?["closed"]?.GetValueKind() != JsonValueKind.True) throw new InvalidOperationException(label + ": close_pane left the pane open.");
                    break;
                }
                case "sleep":
                    await StepAsync(label, async () =>
                    {
                        // Team Comms is watched through a sleep too, once a second.
                        var until = DateTime.UtcNow + TimeSpan.FromSeconds(step["seconds"]!.GetValue<double>());
                        while (DateTime.UtcNow < until)
                        {
                            await WatchCommsAsync(client, step, stop);
                            var left = until - DateTime.UtcNow;
                            if (left > TimeSpan.Zero) await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), stop);
                        }
                        return true;
                    });
                    break;
            }
            // After every step, whatever its op: a quota stop or a prompt only the user answers ends the run here.
            await WatchCommsAsync(client, step, stop);
        }
    }

    /// <summary>configure_teams with the scenario's allowlist added (or none), and the rig's answer checked to hold exactly that allowlist.</summary>
    private static async Task<JsonNode?> ConfigureAsync(RigClient client, Scenario run, JsonObject? teams, CancellationToken stop)
    {
        var parameters = (JsonObject?)teams?.DeepClone() ?? new JsonObject();
        parameters["tool_allowlist"] = run.ToolAllowlist is { } tools ? new JsonArray([.. tools.Select(tool => (JsonNode?)JsonValue.Create(tool))]) : null;
        var answer = await client.CallAsync("configure_teams", parameters, CallTimeout, stop);
        var expected = run.ToolAllowlist?.Select(RigRules.BareTool).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var held = (answer?["tool_allowlist"] as JsonArray)?.Select(item => item?.GetValue<string>() ?? "").Order(StringComparer.Ordinal).ToList();
        if (expected is null ? held is not null : held is null || !expected.SequenceEqual(held, StringComparer.Ordinal))
            throw new InvalidOperationException("The rig does not hold the scenario's tool allowlist: " + (answer?["tool_allowlist"]?.ToJsonString() ?? "none") + ".");
        return answer;
    }

    /// <summary>
    /// The allowlist proven enforced, through the very check every control-pipe call passes first (probe_tool): each delegation tool
    /// SicTerm carries over its pipe is refused unless named, and allowed when named.
    /// </summary>
    private static async Task<JsonNode?> ProveAllowlistAsync(RigClient client, IReadOnlyList<string> tools, CancellationToken stop)
    {
        var named = tools.Select(RigRules.BareTool).ToHashSet(StringComparer.Ordinal);
        var proof = new JsonObject();
        foreach (var tool in RigRules.GatedTools)
        {
            var probe = await client.CallAsync("probe_tool", new JsonObject { ["method"] = tool }, CallTimeout, stop);
            var allowed = probe?["allowed"]?.GetValueKind() == JsonValueKind.True;
            if (allowed != named.Contains(tool)) throw new InvalidOperationException($"The rig's allowlist is not enforced: {tool} is {(allowed ? "allowed" : "refused")}.");
            proof[tool] = allowed ? "allowed" : "refused";
        }
        return proof;
    }

    private string PaneOf(JsonObject step) => _panes[Str(step, "pane")!];

    /// <summary>
    /// Team Comms since the last look: a sub-agent stopped at its usage limit ends the run as QUOTA, and one waiting on a prompt only
    /// the user answers as BLOCKED, unless the step says <c>allow_blocked: true</c> (a scenario that answers the prompt itself).
    /// </summary>
    private async Task WatchCommsAsync(RigClient client, JsonObject step, CancellationToken stop)
    {
        var comms = await client.CallAsync("read_comms", new JsonObject { ["since_id"] = _commsSeen, ["limit"] = 300 }, CallTimeout, stop);
        if (comms?["last_id"] is JsonValue last && last.TryGetValue<long>(out var lastId)) _commsSeen = Math.Max(_commsSeen, lastId);
        foreach (var entry in (comms?["entries"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var kind = Str(entry, "kind");
            if (kind == "Quota") throw new RunStop(RigRules.Quota, "A sub-agent stopped at its usage limit: " + Str(entry, "text"));
            if (kind == "Blocked" && step["allow_blocked"]?.GetValueKind() != JsonValueKind.True)
                throw new RunStop(RigRules.Blocked, "A sub-agent is waiting on a prompt only the user answers: " + Str(entry, "text"));
        }
    }

    // ---- waiting ----

    private static async Task<JsonNode?> WaitReadyAsync(RigClient client, RigProcess process, string data, string run, CancellationToken stop)
    {
        JsonNode? ping = null;
        await WaitForAsync("SicTerm to finish agent detection", TimeSpan.FromSeconds(90), async due =>
        {
            ping = await client.CallAsync("ping", null, CallTimeout, due);
            return ping?["ready"]?.GetValue<bool>() == true;
        }, stop);
        if (ping?["pid"]?.GetValue<int>() != process.Id) throw new InvalidOperationException("The rig answered for another process than the one started.");
        if (!string.Equals(Str(ping, "data_dir"), data, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The rig runs on another data folder: " + Str(ping, "data_dir"));
        if (Str(ping, "temp") is not { } temp || !RigRules.IsInside(run, temp)) throw new InvalidOperationException("The rig's TEMP is outside the scratch folder: " + Str(ping, "temp"));
        return ping;
    }

    private static async Task WaitForScreenAsync(RigClient client, string pane, string text, TimeSpan budget, CancellationToken stop, Func<CancellationToken, Task>? alsoEachTick = null)
    {
        await WaitForAsync("\"" + text + "\" on the pane's screen", budget, async due =>
        {
            if (alsoEachTick is not null) await alsoEachTick(due);
            var screen = await client.CallAsync("read_screen", new JsonObject { ["pane_id"] = pane }, CallTimeout, due);
            return (Str(screen, "text") ?? "").Contains(text, StringComparison.Ordinal);
        }, stop);
    }

    /// <summary>Polls <paramref name="done"/> until it holds, within <paramref name="budget"/> and the run's wall clock, as <see cref="RigDriverRules.PollAsync"/> does; TIMEOUT when the budget runs out.</summary>
    private static async Task WaitForAsync(string what, TimeSpan budget, Func<CancellationToken, Task<bool>> done, CancellationToken stop)
    {
        if (!await RigDriverRules.PollAsync(budget, Poll, done, stop)) throw new RunStop(RigRules.Timeout, "Timed out after " + budget.TotalSeconds + " seconds waiting for " + what + ".");
    }

    // ---- the record ----

    private T Step<T>(string name, Func<T> work)
    {
        var at = _clock.ElapsedMilliseconds;
        try { var value = work(); Record(name, true, _clock.ElapsedMilliseconds - at, null); return value; }
        catch (Exception exception) { Record(name, false, _clock.ElapsedMilliseconds - at, exception.Message); throw; }
    }

    private async Task<T> StepAsync<T>(string name, Func<Task<T>> work)
    {
        var at = _clock.ElapsedMilliseconds;
        try { var value = await work(); Record(name, true, _clock.ElapsedMilliseconds - at, null); return value; }
        catch (Exception exception) { Record(name, false, _clock.ElapsedMilliseconds - at, exception.Message); throw; }
    }

    private void Record(string name, bool ok, long milliseconds, string? detail) =>
        _steps.Add(new JsonObject { ["name"] = name, ["ok"] = ok, ["ms"] = milliseconds, ["detail"] = detail });

    private void Fail(string status, string reason)
    {
        if (_status != RigRules.Pass) return;
        _status = status;
        _reason = reason;
    }

    /// <summary>Every pane's screen, for a run that did not pass.</summary>
    private async Task CaptureScreensAsync(RigClient client)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (await client.CallAsync("list_panes", null, TimeSpan.FromSeconds(5), limit.Token) is not JsonArray panes) return;
            foreach (var pane in panes.OfType<JsonObject>())
            {
                if (Str(pane, "pane_id") is not { } id) continue;
                var screen = await client.CallAsync("read_screen", new JsonObject { ["pane_id"] = id }, TimeSpan.FromSeconds(5), limit.Token);
                _captures["failure:" + id] = Str(screen, "text");
            }
        }
        catch (Exception exception) when (exception is RigCallException or TimeoutException or IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException or JsonException)
        {
            _captures["failure:capture"] = exception.Message;
        }
    }

    internal static string? Str(JsonNode? node, string name) => RigClient.Str(node, name);
}
