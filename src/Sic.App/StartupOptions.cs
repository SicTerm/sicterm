using System.Text.Json;

namespace Sic.App;

/// <summary>
/// The command line. <see cref="Quit"/> (<c>--quit</c>) asks the SIC running with the data folder to quit, as its tray menu's
/// Quit does, and starts nothing: for scripts, and for testing an update that is applied when SIC quits. <see cref="Open"/>
/// (<c>--open &lt;folder&gt;</c>, with <c>--agent &lt;id&gt;</c> to start that agent there at once) is what File Explorer's Open in SIC
/// runs: handed to the SIC already running with the data folder, or carried out by this one once its window is up.
/// <see cref="Isolated"/> says the data folder was given on the command line, as the smoke and review scripts do: such a copy
/// never touches the Explorer menu, which belongs to the SIC of the default folder. <see cref="Measure"/>
/// (<c>--measure-hidden-output</c>) runs the hidden-page measurement instead of the smoke (MainWindow.Measure.cs), with the
/// smoke's isolation. <see cref="WithoutIdentity"/> (<c>--without-identity</c>) tells the smoke the build left out the Explorer
/// command DLL and the signed identity package on purpose (Publish-App.ps1 -SkipIdentity), so it does not check them. <see cref="SetupGaps"/>
/// (<c>--setup-gaps both|powershell|agent</c>) has the run stand in for a PC without PowerShell 7, without an agent, or without
/// either, so Get set up (MainWindow.Setup.cs) can be looked at on a PC that has them; nothing is uninstalled or hidden. <see cref="WslCheck"/>
/// (<c>--wsl-check &lt;distribution&gt;</c>) runs the WSL2 check instead of the smoke (MainWindow.WslCheck.cs), with the smoke's isolation.
/// <see cref="AppMode"/> (<c>--enable-app-mode</c>) opens the gate before the app view, for its development (<see cref="AppModeGate"/>).
/// </summary>
internal sealed record StartupOptions(bool SmokeTest, string DataDirectory, string? ReportPath, bool RestoreOnly = false, bool MigrateLegacyState = false, bool Quit = false,
    Sic.Core.Shell.OpenRequest? Open = null, bool Isolated = false, OutputMeasure? Measure = null, bool WithoutIdentity = false, Sic.Core.Shell.SetupGap? SetupGaps = null, WslCheck? WslCheck = null,
    IReadOnlyList<string>? SmokeSections = null, bool AppMode = false
#if SICTERM_TEST_RIG
    , string? RigPipe = null, string? RigWorkspace = null
#endif
    )
{
    /// <summary>Never the package id (SicTerm): that names the install folder in %LOCALAPPDATA%, which an uninstall deletes (docs/decisions/installer.md).</summary>
    internal const string DataFolderName = "SuperIntelligentChat";
    internal const string LegacyDataFolderName = "CommandCentral";

    private static IEnumerable<string> OwnDataFolders => new[] { DataFolderName, LegacyDataFolderName }.Select(name => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name));

    internal static StartupOptions Parse(string[] arguments)
    {
        string? refusalReport = null;
        return Parse(arguments, ref refusalReport);
    }

    /// <param name="refusalReport">
    /// Set for a command line that is refused, when a script may be waiting to be told why: the file that --report named, once it and --terminal-smoke-test have each been
    /// read as an option. Nothing after the refusal is looked at, and the value of another option is never taken for one of the two, so no file is written that was not named for it.
    /// </param>
    internal static StartupOptions Parse(string[] arguments, ref string? refusalReport)
    {
        var smokeTest = false;
        var terminalSmoke = false;
        var restoreOnly = false;
        var quit = false;
        var withoutIdentity = false;
        var appMode = false;
        Sic.Core.Shell.SetupGap? setupGaps = null;
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataFolderName);
        var explicitDirectory = false;
        string? report = null, openFolder = null, openAgent = null;
        OutputMeasure? measure = null;
        string? wslCheck = null;
        var wslShutdown = false;
        var wslAgents = false;
        IReadOnlyList<string>? smokeSections = null;
#if SICTERM_TEST_RIG
        string? rigPipe = null, rigWorkspace = null;
#endif
        static double Number(string text) => double.Parse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
        for (var index = 0; index < arguments.Length; index++)
        {
            switch (arguments[index])
            {
                case "--terminal-smoke-test": smokeTest = terminalSmoke = true; break;
                case "--restore-smoke-test": smokeTest = true; restoreOnly = true; break;
                case "--measure-hidden-output": smokeTest = true; measure ??= new OutputMeasure(); break;
                case "--measure-rate" when index + 1 < arguments.Length: measure = (measure ?? new OutputMeasure()) with { Kilobytes = (int)Number(arguments[++index]) }; break;
                case "--measure-minutes" when index + 1 < arguments.Length: measure = (measure ?? new OutputMeasure()) with { HiddenMinutes = Number(arguments[++index]) }; break;
                case "--measure-tray-minutes" when index + 1 < arguments.Length: measure = (measure ?? new OutputMeasure()) with { TrayMinutes = Number(arguments[++index]) }; break;
                case "--measure-burst" when index + 1 < arguments.Length: measure = (measure ?? new OutputMeasure()) with { BurstMegabytes = (int)Number(arguments[++index]) }; break;
                case "--measure-burst-after" when index + 1 < arguments.Length: measure = (measure ?? new OutputMeasure()) with { BurstAfterSeconds = Number(arguments[++index]) }; break;
                case "--wsl-check" when index + 1 < arguments.Length: smokeTest = true; wslCheck = arguments[++index]; break;
                case "--wsl-allow-shutdown": wslShutdown = true; break;
                case "--wsl-check-agents": wslAgents = true; break;
                // Checked here, before anything starts: a name the smoke does not know is refused with the names it does.
                case "--smoke-section" when smokeSections is not null: throw new ArgumentException("--smoke-section is given once, with every section's name in it, comma-separated.");
                case "--smoke-section" when index + 1 < arguments.Length: smokeSections = Sic.Core.Shell.SmokeSections.Parse(arguments[++index]); break;
                case "--data-dir" when index + 1 < arguments.Length: directory = Path.GetFullPath(arguments[++index]); explicitDirectory = true; break;
                // Another option in its place is a value left out, not a file of that name.
                case "--report" when index + 1 < arguments.Length && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal): report = Path.GetFullPath(arguments[++index]); break;
                case "--quit": quit = true; break;
                case "--without-identity": withoutIdentity = true; break;
                case AppModeGate.Option: appMode = true; break;
                case "--setup-gaps" when index + 1 < arguments.Length && Enum.TryParse<Sic.Core.Shell.SetupGap>(arguments[index + 1], ignoreCase: true, out var gaps): setupGaps = gaps; index++; break;
                // Explorer hands a drive over as "C:\" and a folder without its trailing separator; both are kept as given, made full.
                case "--open" when index + 1 < arguments.Length: openFolder = Path.GetFullPath(arguments[++index]); break;
                case "--agent" when index + 1 < arguments.Length: openAgent = arguments[++index]; break;
#if SICTERM_TEST_RIG
                case "--rig-pipe" when index + 1 < arguments.Length: rigPipe = arguments[++index]; break;
                case "--rig-workspace" when index + 1 < arguments.Length: rigWorkspace = arguments[++index]; break;
#endif
                default: throw new ArgumentException("Unknown or incomplete application option: " + arguments[index]);
            }
            if (terminalSmoke) refusalReport = report;
        }
        if (smokeTest && report is null) throw new ArgumentException("The smoke test requires --report.");
        // A smoke run rewrites the settings, the layout and the catalog it runs on, so it never runs on the account's own.
        if (smokeTest && !explicitDirectory) throw new ArgumentException("The smoke test requires --data-dir.");
        if (openAgent is not null && openFolder is null) throw new ArgumentException("--agent needs --open <folder>.");
        if (openFolder is not null && (smokeTest || quit)) throw new ArgumentException("--open cannot be combined with --quit or a smoke test.");
        if (measure is not null && (restoreOnly || !explicitDirectory || measure.Kilobytes is < 1 or > 100_000 || measure.HiddenMinutes < 0 || measure.TrayMinutes < 0
            || measure.BurstMegabytes is < 0 or > 1000 || measure.BurstAfterSeconds < 0))
            throw new ArgumentException("--measure-hidden-output needs --data-dir, a rate from 1 to 100000 KB/s, a burst of at most 1000 MB and no negative times, and is not a restore check.");
        if ((wslShutdown || wslAgents) && wslCheck is null || wslCheck is not null && (restoreOnly || measure is not null || !Sic.Core.Hosts.HostTarget.IsValidName(wslCheck)))
            throw new ArgumentException("--wsl-check needs a distribution's name and runs alone; --wsl-allow-shutdown and --wsl-check-agents are only for it.");
        // It enables and disables a distribution for real, so it never runs on settings that anyone uses.
        if (wslCheck is not null && Sic.Core.Shell.ScratchData.Problem(directory, OwnDataFolders) is { } refusedData) throw new ArgumentException("--wsl-check needs an empty --data-dir of its own: " + refusedData + ".");
        if (smokeSections is not null && (!terminalSmoke || restoreOnly || quit || measure is not null || wslCheck is not null))
            throw new ArgumentException("--smoke-section chooses sections of --terminal-smoke-test, and goes with nothing else.");
        var options = new StartupOptions(smokeTest, directory, report, restoreOnly, MigrateLegacyState: !explicitDirectory && !smokeTest && !quit, Quit: quit,
            Open: openFolder is null ? null : new Sic.Core.Shell.OpenRequest(openFolder, openAgent), Isolated: explicitDirectory, Measure: measure, WithoutIdentity: withoutIdentity, SetupGaps: setupGaps, WslCheck: wslCheck is null ? null : new(wslCheck, wslShutdown, wslAgents), SmokeSections: smokeSections, AppMode: appMode);
#if SICTERM_TEST_RIG
        if (rigPipe is not null) options = options with { RigPipe = CheckRigPipe(rigPipe, directory, explicitDirectory, smokeTest, quit, openFolder is not null) };
        if (rigWorkspace is not null) options = options with { RigWorkspace = CheckRigWorkspace(rigWorkspace, directory, rigPipe is not null, explicitDirectory) };
#endif
        return options;
    }

#if SICTERM_TEST_RIG
    /// <summary>
    /// The rig build's <c>--rig-pipe &lt;name&gt;</c> (MainWindow.Rig.cs), checked before anything starts; the name itself never goes
    /// into a message, which the launch log would keep. Only with <c>--data-dir</c>; never with a smoke run, <c>--quit</c> or
    /// <c>--open</c>; a name of exactly <c>sic-rig-</c> and 32 lower-case hex digits, which the driver makes at random; and the
    /// scratch layout <see cref="Sic.Rig.RigRules.CheckRigLaunch"/> asks for: never SicTerm's own or legacy data folder, a data
    /// folder named data, TEMP and TMP both its sibling temp, so the task files SicTerm keeps under %TEMP% stay in the
    /// run's scratch too, and no junction or link at or above any of them.
    /// </summary>
    internal static string CheckRigPipe(string name, string dataDirectory, bool explicitDirectory, bool smokeTest, bool quit, bool open)
    {
        if (!explicitDirectory) throw new ArgumentException("--rig-pipe needs --data-dir.");
        if (smokeTest || quit || open) throw new ArgumentException("--rig-pipe cannot be combined with a smoke test, --quit or --open.");
        if (!Sic.Rig.RigRules.IsValidPipeName(name)) throw new ArgumentException("--rig-pipe needs a name of sic-rig- and 32 lower-case hex digits.");
        if (Sic.Rig.RigRules.CheckRigLaunch(dataDirectory, Environment.GetEnvironmentVariable("TEMP"), Environment.GetEnvironmentVariable("TMP"),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) is { } refused)
            throw new ArgumentException("--rig-pipe refused: " + refused);
        return name;
    }

    /// <summary>
    /// The rig build's <c>--rig-workspace &lt;folder&gt;</c>: a shared workspace the driver reuses run after run (so an agent's
    /// trust in a folder is asked once), where panes may open besides the run's scratch folder. Only with <c>--rig-pipe</c> and
    /// <c>--data-dir</c>; resolved and checked by <see cref="Sic.Rig.RigRules.CheckRigWorkspace"/>: a plain long drive path with no
    /// junction or link at or above it, never SicTerm's own folders, ~\.gemini, the user profile, %LOCALAPPDATA% or the system
    /// temp folder itself, never overlapping the data folder, the run's scratch folder or this app's folder, and holding the
    /// rig's marker file, which the driver writes.
    /// </summary>
    internal static string CheckRigWorkspace(string workspace, string dataDirectory, bool rigPipe, bool explicitDirectory)
    {
        if (!rigPipe || !explicitDirectory) throw new ArgumentException("--rig-workspace needs --rig-pipe and --data-dir.");
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var scratch = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dataDirectory));
        // TEMP and TMP are the run's own here (CheckRigPipe saw to that): the system's is %LOCALAPPDATA%\Temp.
        if (Sic.Rig.RigRules.CheckRigWorkspace(workspace, localAppData, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                [Path.Combine(localAppData, "Temp")],
                [("the data folder", dataDirectory), ("the run's scratch folder", scratch), ("SicTerm's own folder", AppContext.BaseDirectory)],
                requireMarker: true, out var resolved) is { } refused)
            throw new ArgumentException("--rig-workspace refused: " + refused);
        return resolved;
    }
#endif

    /// <summary>
    /// First launch after the rename from Command Central: copies the previous settings, tab layout and catalog into the
    /// new data folder when it is still empty. The old files are read, never moved or deleted.
    /// </summary>
    internal static bool CopyLegacyState(string directory)
    {
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LegacyDataFolderName);
        if (File.Exists(Path.Combine(directory, "settings.json")) || !File.Exists(Path.Combine(legacy, "settings.json"))) return false;
        Directory.CreateDirectory(directory);
        foreach (var name in new[] { "settings.json", "layout.json", "catalog.db", "catalog.db-wal", "catalog.db-shm" })
        {
            var source = Path.Combine(legacy, name);
            if (File.Exists(source)) File.Copy(source, Path.Combine(directory, name), overwrite: false);
        }
        return true;
    }

    internal void WriteReport(object report)
    {
        if (ReportPath is not null) Write(ReportPath, report);
    }

    private static void Write(string path, object report)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Writes the report of a launch that has failed already, to <paramref name="path"/> if there is one. A file that cannot be written is no second failure: what was wrong is returned, null for nothing.</summary>
    internal static string? TryWriteReport(string? path, object report)
    {
        if (path is null) return null;
        try { Write(path, report); return null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return exception.Message; }
    }

    internal void Trace(string stage)
    {
        if (!SmokeTest || ReportPath is null) return;
        File.AppendAllText(ReportPath + ".trace", DateTimeOffset.UtcNow.ToString("O") + " " + stage + Environment.NewLine);
    }
}

/// <summary>
/// The hidden-page measurement's settings (MainWindow.Measure.cs): the fixture's output rate in kilobytes a second, how long the
/// pane's tab stays hidden behind another, and how long the window then stays in the tray with the pane's tab selected; and,
/// when <see cref="BurstMegabytes"/> is set, a burst of that many megabytes printed as fast as the pipe takes it, that many
/// seconds after the tab was hidden.
/// </summary>
internal sealed record OutputMeasure(int Kilobytes = 100, double HiddenMinutes = 10, double TrayMinutes = 2, int BurstMegabytes = 0, double BurstAfterSeconds = 90);

/// <summary>The WSL2 check's settings (MainWindow.WslCheck.cs): the distribution, whether the check may stop it, with everything in it, and whether it also looks for agents there and reads their history.</summary>
internal sealed record WslCheck(string Distribution, bool AllowShutdown = false, bool Agents = false);
