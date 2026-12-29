using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Velopack;

namespace Sic.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] arguments)
    {
        // First, before the arguments are read: Setup and the updater run SicTerm.exe with hook arguments of their own, which
        // Velopack handles and exits on. It would also apply a downloaded update at any launch, closing a running SIC and its
        // agents to do so when a second launch only meant to bring the window forward; SIC applies updates itself instead,
        // below once it owns the data folder, and at quit.
        // The hooks put Open in SIC on File Explorer's menu for the installed copy and take it off at uninstall; each runs in a
        // process of its own that Velopack ends when the callback returns (docs/decisions/explorer-menu.md).
        VelopackApp.Build().SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => ExplorerMenuRegistration.TryRegisterInstalled(fresh: true))
            .OnAfterUpdateFastCallback(_ => ExplorerMenuRegistration.TryRegisterInstalled(fresh: false))
            .OnBeforeUninstallFastCallback(_ => { ExplorerMenuRegistration.TryUnregisterInstalled(); StartupRegistration.TryRemoveInstalled(); })
            .Run();
        StartupOptions? options = null;
        string? refusalReport = null;
        try
        {
            options = StartupOptions.Parse(arguments, ref refusalReport);
            Directory.CreateDirectory(options.DataDirectory);
#if SICTERM_TEST_RIG
            // Checked again once the data folder exists: nothing may have put a junction in its way between the check and the creation.
            if (options.RigPipe is not null && Sic.Rig.RigRules.FindReparsePoint(options.DataDirectory) is { } reparse)
                throw new ArgumentException("--rig-pipe refused: a junction or link lies at or above the data folder: " + reparse);
            if (options.RigWorkspace is not null && Sic.Rig.RigRules.CheckWorkspaceMarker(options.RigWorkspace) is { } unowned) throw new ArgumentException("--rig-workspace refused: " + unowned);
            if (options.RigWorkspace is not null && Sic.Rig.RigRules.FindReparsePoint(options.RigWorkspace) is { } linked)
                throw new ArgumentException("--rig-workspace refused: a junction or link lies at or above the workspace: " + linked);
#endif
            Diagnostics.Start(options.DataDirectory);
            AppModeGate.Launch(AppModeGate.Asked(options.AppMode, Environment.GetEnvironmentVariable(AppModeGate.Variable), options.SmokeTest));
            var logged = arguments;
#if SICTERM_TEST_RIG
            // The rig pipe's name stays out of the data folder, the log included.
            logged = Sic.Rig.RigRules.Redact(arguments);
#endif
            Diagnostics.Log("launch: " + (logged.Length == 0 ? "(no arguments)" : string.Join(' ', logged)) + " from " + Environment.ProcessPath);
            // Started from a pane (of another SicTerm, or under Claude Code), SicTerm would hand that pane's pipe and token, or Claude
            // Code's child-session mark, down to every pane of its own: cleared before any pane starts; the names alone are logged.
            if (Sic.Core.Teams.TeamVariables.ClearInherited(Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable) is { Count: > 0 } cleared)
                Diagnostics.Log("launch: inherited variables cleared: " + string.Join(", ", cleared));
            if (options.Quit) { Diagnostics.Log("quit requested of the running SIC"); SingleInstance.RequestQuit(options.DataDirectory); return; }
            // The smoke holds its data folder too, so that a second SicTerm.exe --open for that folder reaches it the way one reaches a real SIC.
            if (!SingleInstance.TryAcquire(options.DataDirectory, options.Open)) { Diagnostics.Log("handed to the running SIC; exiting"); return; }
            if (!options.SmokeTest && Updates.ApplyPendingAndRestart(arguments)) { Diagnostics.Log("applying a pending update and restarting"); return; }
            // SicTerm's own folder as the current one from here on, once the relative paths of the command line are read (Parse made
            // them full) and a restart for an update has taken the arguments as they came: Windows looks for a program started by its
            // bare name in the current folder first, and the folder SicTerm was started from (a download folder, a repository) could
            // hold one of that name (security review, December 4, 2026).
            try { Environment.CurrentDirectory = AppContext.BaseDirectory; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Diagnostics.Log("current folder not changed: " + exception.Message); }
            if (options.MigrateLegacyState)
            {
                try { StartupOptions.CopyLegacyState(options.DataDirectory); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* Start fresh; the previous folder is untouched and can be copied by hand. */ }
            }
            if (options.ReportPath is not null)
            {
                // Diagnostics only: a XAML stowed exception never reaches the managed handlers, but the managed exception that caused it is visible here.
                var firstChanceLog = options.ReportPath + ".firstchance";
                AppDomain.CurrentDomain.FirstChanceException += (_, args) =>
                {
                    try { File.AppendAllText(firstChanceLog, DateTimeOffset.UtcNow.ToString("O") + " " + args.Exception + Environment.NewLine + "--- managed stack at throw ---" + Environment.NewLine + Environment.StackTrace + Environment.NewLine + Environment.NewLine); }
                    catch (Exception) { /* never let diagnostics fail the app */ }
                };
            }
            options.Trace("managed-entry");
            WinRT.ComWrappersSupport.InitializeComWrappers();
            options.Trace("com-wrappers-ready");
            Application.Start(_ =>
            {
                options.Trace("application-start-callback");
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                new SicApplication(options);
            });
        }
        catch (Exception exception)
        {
            Diagnostics.Log("fatal: " + exception);
            Environment.ExitCode = 1;
            if (StartupOptions.TryWriteReport(options is null ? refusalReport : options.ReportPath, new { success = false, error = exception.ToString() }) is { } unwritten) Diagnostics.Log("its report was not written: " + unwritten);
        }
        Diagnostics.Log("exit " + Environment.ExitCode);
    }
}

public sealed partial class SicApplication : Application
{
    private readonly StartupOptions _options;
    private MainWindow? _window;

    internal SicApplication(StartupOptions options)
    {
        _options = options;
        _options.Trace("application-constructor");
        UnhandledException += (_, args) =>
        {
            Diagnostics.Log("unhandled exception, exiting: " + args.Message + Environment.NewLine + args.Exception);
            _options.Trace("xaml-unhandled: " + args.Message);
            _options.WriteReport(new { success = false, error = args.Exception.ToString(), xamlMessage = args.Message });
            Environment.ExitCode = 1;
            args.Handled = true;
            Exit();
        };
        if (_options.ReportPath is not null)
        {
            // Diagnostics only: surface XAML errors through UnhandledException instead of a native fail-fast so the report names them.
            DebugSettings.FailFastOnErrors = false;
            DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High;
            DebugSettings.IsXamlResourceReferenceTracingEnabled = true;
            DebugSettings.XamlResourceReferenceFailed += (_, args) => _options.Trace("xaml-resource-failed: " + args.Message);
        }        InitializeComponent();
        _options.Trace("control-resources-ready");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _options.Trace("on-launched");
        try { _window = new MainWindow(_options); }
        catch (Sic.Core.State.StateFileException exception) when (!_options.SmokeTest && _options.ReportPath is null)
        {
            // Before any window shows: a launch that ended here said nothing at all. The smoke and --report carry the error instead.
            Diagnostics.Log("fatal, a state file could not be read: " + exception);
            MessageBox(0, exception.Notice, "SicTerm", 0x10);
            Environment.ExitCode = 1;
            Exit();
            return;
        }
        _options.Trace("window-constructed");
        _window.Activate();
        _options.Trace("window-activated");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBox(nint owner, string text, string caption, uint type);
}
